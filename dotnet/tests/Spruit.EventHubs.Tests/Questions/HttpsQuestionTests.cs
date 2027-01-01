using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tests.Storage;
using Xunit;

#pragma warning disable VSTHRD003 // The tests start a question, do something else meanwhile, and wait for it only then.
#pragma warning disable IDISP001, IDISP004 // The handler disposes of its connection, and the notes of what was sent hold nothing.

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>One question to a hub over HTTPS, from the token to the answer. The hub is a server on this machine.</summary>
public sealed class HttpsQuestionTests
{
    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private readonly SetClock _clock = new();
    private readonly CountingCredential _credential = new();
    private readonly List<HttpRequestMessage> _sent = [];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Gives a token, as often as somebody asks.</summary>
    private sealed class CountingCredential : TokenCredential
    {
        public int Calls { get; private set; }

        public Exception? Fails { get; set; }

        /// <summary>If there is one, it gives no token: it says here that it was asked, and waits until it is told to stop.</summary>
        public TaskCompletionSource? HangsAfter { get; init; }

        public string? Scope { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override async ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            Scope = requestContext.Scopes.ShouldHaveSingleItem();
            if (Fails is { } failure)
            {
                throw failure;
            }
            if (HangsAfter is { } isAsked)
            {
                isAsked.SetResult();
                await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
            }
            return new AccessToken($"token-{Calls}", DateTimeOffset.MaxValue);
        }
    }

    /// <summary>Notes what is sent, and leads it to a server on this machine.</summary>
    private sealed class Road(List<HttpRequestMessage> sent, int port, HttpMessageHandler inner)
        : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            // The address is changed below, so a copy keeps the one that was asked for.
#pragma warning disable CA2000 // It holds nothing.
            sent.Add(
                new HttpRequestMessage(request.Method, request.RequestUri)
                {
                    Version = request.Version,
                    VersionPolicy = request.VersionPolicy,
                }
            );
#pragma warning restore CA2000
            request.RequestUri = new UriBuilder(request.RequestUri!)
            {
                Scheme = "http",
                Host = "127.0.0.1",
                Port = port,
            }.Uri;
            StorageServer.Mark(request, port);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>In the place of the connection: does what the test says.</summary>
    private sealed class Instead(Func<CancellationToken, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(answer(cancellationToken));
    }

    /// <summary>
    /// A body that says when somebody reads it. It is a whole answer with spaces behind it, and then either has no end or doesn't go on.
    /// </summary>
    private sealed class OddBody(bool goesOn) : Stream
    {
        private readonly byte[] _answer = Encoding.UTF8.GetBytes(RangeText.Answer);

        /// <summary>So many bytes were read.</summary>
        public int Given { get; private set; }

        /// <summary>Somebody waits for more, and none comes.</summary>
        public TaskCompletionSource Waits { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsDisposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (Given >= _answer.Length && !goesOn)
            {
                Waits.TrySetResult();
                await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
            }
            int count = Math.Min(buffer.Length, 1_000);
            for (int i = 0; i < count; i++)
            {
                buffer.Span[i] = Given + i < _answer.Length ? _answer[Given + i] : (byte)' ';
            }
            Given += count;
            return count;
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private HttpsQuestion To(int port, CountingCredential? credential = null) =>
        new(
            credential ?? _credential,
            new CountedTries(),
            _clock,
#pragma warning disable CA2000 // The question disposes of it.
            () => new Road(_sent, port, HttpsQuestion.CreateHandler())
#pragma warning restore CA2000
        );

    private HttpsQuestion To(StorageServer server) => To(server.Port);

    private HttpsQuestion Through(Func<CancellationToken, HttpResponseMessage> answer) =>
        new(_credential, new CountedTries(), _clock, () => new Instead(answer));

    private static async Task<RangeReply> AskAsync(HttpsQuestion asks, CancellationToken? stop = null) =>
        await asks.AskAsync(RangeText.Question, stop ?? Cancel).WaitAsync(s_longEnough, Cancel);

    private static void ShouldFail(RangeReply reply, QuestionFailure why)
    {
        reply.Way.ShouldBe(QuestionWay.Https);
        reply.Answer.ShouldBeNull();
        reply.Failure.ShouldBe(why);
        reply.Connection.ShouldBeNull();
    }

    private static void ShouldBeTheAnswer(RangeReply reply)
    {
        reply.Failure.ShouldBeNull();
        reply.Way.ShouldBe(QuestionWay.Https);
        (reply.Answer?.Range?.OldestNumber, reply.Answer?.Range?.NewestNumber).ShouldBe((0, 59));
    }

    [Fact]
    public async Task Ask_AnAnswer_IsGivenAfterOneRequest()
    {
        await using StorageServer server = new(static _ => ServerAnswer.Of(200, RangeText.Answer));

        ShouldBeTheAnswer(await AskAsync(To(server)));

        ServerRequest request = server.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("GET");
        request.Headers["Authorization"].ShouldBe("Bearer token-1");
        _credential.Scope.ShouldBe("https://eventhubs.azure.net/.default");
        HttpRequestMessage sent = _sent.ShouldHaveSingleItem();
        sent.RequestUri!.AbsoluteUri.ShouldBe(
            "https://example.servicebus.windows.net/orders/consumergroups/%24Default/partitions/0?timeout=60&api-version=2015-01"
        );
        (sent.Version, sent.VersionPolicy).ShouldBe((HttpVersion.Version11, HttpVersionPolicy.RequestVersionExact));
    }

    /// <summary>The hub answers about partition 0 all the same.</summary>
    [Fact]
    public async Task Ask_AboutAnotherPartition_AsksForThatAndTakesNoOthersAnswer()
    {
        await using StorageServer server = new(static _ => ServerAnswer.Of(200, RangeText.Answer));
        RangeQuestion question = new("other.example.net", "rides", "night-shift", "17");

        ShouldFail(
            await To(server).AskAsync(question, Cancel).WaitAsync(s_longEnough, Cancel),
            QuestionFailure.InvalidAnswer
        );

        _sent
            .ShouldHaveSingleItem()
            .RequestUri!.AbsoluteUri.ShouldBe(
                "https://other.example.net/rides/consumergroups/night-shift/partitions/17?timeout=60&api-version=2015-01"
            );
    }

    [Fact]
    public async Task Ask_APartitionThatNeverHadAnEvent_SaysSo()
    {
        await using StorageServer server = new(static _ => ServerAnswer.Of(200, RangeText.Never));

        (await AskAsync(To(server))).Answer.ShouldBe(new RangeAnswer(null));
    }

    [Theory]
    [InlineData(204, nameof(QuestionFailure.Other))]
    [InlineData(400, nameof(QuestionFailure.Other))]
    [InlineData(401, nameof(QuestionFailure.RightRefused))]
    [InlineData(403, nameof(QuestionFailure.RightRefused))]
    [InlineData(404, nameof(QuestionFailure.NotFound))]
    [InlineData(429, nameof(QuestionFailure.Busy))]
    [InlineData(500, nameof(QuestionFailure.InternalError))]
    [InlineData(503, nameof(QuestionFailure.Busy))]
    [InlineData(504, nameof(QuestionFailure.Other))]
    public async Task Ask_AnotherStatus_SaysWhatItMeansAndAsksOnce(int status, string why)
    {
        // A valid answer behind it does not count.
        await using StorageServer server = new(_ => ServerAnswer.Of(status, status == 204 ? "" : RangeText.Answer));

        ShouldFail(await AskAsync(To(server)), Enum.Parse<QuestionFailure>(why));

        server.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Ask_ARedirect_IsNotFollowed()
    {
        await using StorageServer server = new(static request =>
            request.Target is "/elsewhere"
                ? ServerAnswer.Of(200, RangeText.Answer)
                : ServerAnswer.Of(307, "", "Location: /elsewhere\r\n")
        );

        ShouldFail(await AskAsync(To(server)), QuestionFailure.Other);

        server.Requests.Count.ShouldBe(1);
    }

    /// <summary>.NET would send the request again by itself, over another connection. That one is refused.</summary>
    [Fact]
    public async Task Ask_AHubThatHangsUpWithoutAnAnswer_IsAskedOnce()
    {
        await using StorageServer server = new(static _ => null);

        ShouldFail(await AskAsync(To(server)), QuestionFailure.BrokenOff);

        (server.Requests.Count, server.Connections).ShouldBe((1, 1));
    }

    /// <summary>The hub has said how long the body is, and hangs up before its end.</summary>
    [Fact]
    public async Task Ask_AnAnswerThatEndsEarly_IsBrokenOff()
    {
        await using StorageServer server = new(static _ => new ServerAnswer(
            200,
            [Encoding.UTF8.GetBytes(RangeText.Answer)],
            $"Content-Length: {RangeText.Answer.Length + 1}\r\n",
            GivesLength: false
        ));

        ShouldFail(await AskAsync(To(server)), QuestionFailure.BrokenOff);
    }

    /// <summary>Without a length, nobody hears that something is missing. What has come is no whole answer.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(200)]
    public async Task Ask_AnAnswerThatEndsEarlyWithoutALength_IsNotValid(int missing)
    {
        string part = missing == 0 ? "" : RangeText.Answer[..^missing];
        await using StorageServer server = new(_ => new ServerAnswer(
            200,
            [Encoding.UTF8.GetBytes(part)],
            GivesLength: false
        ));

        ShouldFail(await AskAsync(To(server)), QuestionFailure.InvalidAnswer);
    }

    /// <summary>Spaces behind the answer change nothing, up to the longest one that Spruit reads.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1_000_000, false)]
    public async Task Ask_AnAnswerOfTheGreatestLengthAndMore_IsReadUpToIt(int more, bool isRead)
    {
        byte[] body = Encoding.UTF8.GetBytes(RangeText.Answer.PadRight(RangeBody.MostBytes + more));
        await using StorageServer server = new(_ => new ServerAnswer(200, [body]));

        RangeReply reply = await AskAsync(To(server));

        if (isRead)
        {
            ShouldBeTheAnswer(reply);
        }
        else
        {
            ShouldFail(reply, QuestionFailure.InvalidAnswer);
        }
    }

    /// <summary>The body begins like a valid answer, and has no end.</summary>
    [Fact]
    public async Task Ask_ABodyWithoutAnEnd_IsReadUpToTheFirstByteTooMany()
    {
        OddBody body = new(goesOn: true);

        ShouldFail(
            await AskAsync(Through(_ => new HttpResponseMessage { Content = new StreamContent(body) })),
            QuestionFailure.InvalidAnswer
        );

        body.Given.ShouldBe(RangeBody.MostBytes + 1);
        body.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Ask_MoreHeadersThanSpruitReads_IsNotValid()
    {
        string headers = string.Concat(Enumerable.Repeat($"X-More: {new string('a', 1_000)}\r\n", 100));
        await using StorageServer server = new(_ => ServerAnswer.Of(200, RangeText.Answer, headers));

        ShouldFail(await AskAsync(To(server)), QuestionFailure.InvalidAnswer);
    }

    [Fact]
    public async Task Ask_AStatusThatIsNone_IsNotValid()
    {
        await using StorageServer server = new(static _ => ServerAnswer.Of(-1));

        ShouldFail(await AskAsync(To(server)), QuestionFailure.InvalidAnswer);
    }

    [Fact]
    public async Task Ask_AnAnswerInAnotherVersion_IsNotValid()
    {
        HttpsQuestion asks = Through(static _ => new HttpResponseMessage
        {
            Version = HttpVersion.Version10,
            Content = new StringContent(RangeText.Answer),
        });

        ShouldFail(await AskAsync(asks), QuestionFailure.InvalidAnswer);
    }

    /// <summary>The token stays for the next question, and the connection doesn't, although the hub would keep it.</summary>
    [Fact]
    public async Task Ask_Twice_FetchesOneTokenAndConnectsTwice()
    {
        await using StorageServer server = new(static _ =>
            ServerAnswer.Of(200, RangeText.Answer) with
            {
                KeepsOpen = true,
            }
        );
        HttpsQuestion asks = To(server);

        ShouldBeTheAnswer(await AskAsync(asks));
        // .NET itself would close an unused one after a minute.
        await server.LeftAsync(TimeSpan.FromSeconds(40), Cancel);
        ShouldBeTheAnswer(await AskAsync(asks));

        (_credential.Calls, server.Connections).ShouldBe((1, 2));
    }

    /// <summary>If the hub refuses the token, the next question fetches another one. A right that is missing says nothing about the token.</summary>
    [Theory]
    [InlineData(401, "Bearer token-2")]
    [InlineData(403, "Bearer token-1")]
    public async Task Ask_AfterARefusal_TakesANewTokenOnlyIfThatWasRefused(int status, string next)
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(status));
        HttpsQuestion asks = To(server);

        ShouldFail(await AskAsync(asks), QuestionFailure.RightRefused);
        ShouldFail(await AskAsync(asks), QuestionFailure.RightRefused);

        server.Requests.Select(static one => one.Headers["Authorization"]).ShouldBe(["Bearer token-1", next]);
    }

    /// <summary>Nothing goes out, and nobody asks for a token.</summary>
    [Theory]
    [InlineData("example.servicebus.windows.net/", "orders", "$Default", "0")]
    [InlineData("user@example.net", "orders", "$Default", "0")]
    [InlineData("", "orders", "$Default", "0")]
    [InlineData("example.servicebus.windows.net", "orders/other", "$Default", "0")]
    [InlineData("example.servicebus.windows.net", "orders", "..", "0")]
    [InlineData("example.servicebus.windows.net", "orders", "$Default", "0?x=1")]
    public async Task Ask_ANameThatCouldLeadElsewhere_SendsNothing(string host, string hub, string group, string id)
    {
        await using StorageServer server = new(static _ => ServerAnswer.Of(200, RangeText.Answer));

        ShouldFail(
            await To(server).AskAsync(new RangeQuestion(host, hub, group, id), Cancel).WaitAsync(s_longEnough, Cancel),
            QuestionFailure.Other
        );

        (_credential.Calls, server.Connections).ShouldBe((0, 0));
    }

    [Fact]
    public async Task Ask_NobodyListens_HasNoConnection()
    {
        // It has the port, so nobody else gets it, and doesn't listen there.
        using Socket taken = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        taken.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        ShouldFail(await AskAsync(To(((IPEndPoint)taken.LocalEndPoint!).Port)), QuestionFailure.NoConnection);
    }

    /// <summary>The machine trusts nobody who has signed this certificate. So no request goes out.</summary>
    [Fact]
    public async Task Ask_ACertificateThatNobodyTrusts_HasNoConnection()
    {
        using MadeUpChain chain = new(port: 9);
        await using StorageServer server = new(static _ => ServerAnswer.Of(200, RangeText.Answer), chain.Server);
        HttpsQuestion asks = new(_credential, new CountedTries(), _clock, () =>
        {
            SocketsHttpHandler handler = HttpsQuestion.CreateHandler();
            handler.ConnectCallback = async (_, stop) =>
            {
                TcpClient client = new();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, server.Port, stop);
                    return client.GetStream();
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            };
            return handler;
        });

        ShouldFail(await AskAsync(asks), QuestionFailure.NoConnection);

        server.Requests.ShouldBeEmpty();
    }

    /// <summary>What .NET has found wrong, nothing here makes good.</summary>
    [Theory]
    [InlineData(SslPolicyErrors.None, true)]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors, false)]
    [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable, false)]
    public void CreateHandler_ACertificate_IsGoodOnlyIfNothingIsWrong(SslPolicyErrors errors, bool isGood)
    {
        using SocketsHttpHandler handler = HttpsQuestion.CreateHandler();

        handler
            .SslOptions.RemoteCertificateValidationCallback.ShouldNotBeNull()(this, null, null, errors)
            .ShouldBe(isGood);
    }

    public static TheoryData<HttpRequestError, string> Errors() =>
        new()
        {
            { HttpRequestError.NameResolutionError, nameof(QuestionFailure.NoConnection) },
            { HttpRequestError.ConnectionError, nameof(QuestionFailure.NoConnection) },
            { HttpRequestError.SecureConnectionError, nameof(QuestionFailure.NoConnection) },
            { HttpRequestError.ResponseEnded, nameof(QuestionFailure.BrokenOff) },
            { HttpRequestError.InvalidResponse, nameof(QuestionFailure.InvalidAnswer) },
            { HttpRequestError.ConfigurationLimitExceeded, nameof(QuestionFailure.InvalidAnswer) },
            { HttpRequestError.VersionNegotiationError, nameof(QuestionFailure.Other) },
        };

    [Theory]
    [MemberData(nameof(Errors))]
    public async Task Ask_AnErrorOfDotNet_SaysWhatItMeans(HttpRequestError error, string why) =>
        ShouldFail(
            await AskAsync(Through(_ => throw new HttpRequestException(error))),
            Enum.Parse<QuestionFailure>(why)
        );

    [Fact]
    public async Task Ask_AFailureThatNobodyKnows_IsAnother() =>
        ShouldFail(
            await AskAsync(Through(static _ => throw new InvalidOperationException("made up"))),
            QuestionFailure.Other
        );

    [Fact]
    public async Task Ask_NoMemory_SaysSo()
    {
#pragma warning disable CA2201, MA0012 // They stand in for the runtime's.
        ShouldFail(
            await AskAsync(Through(static _ => throw new HttpRequestException("made up", new OutOfMemoryException()))),
            QuestionFailure.NoMemory
        );
        _credential.Fails = new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
        using HttpResponseMessage unused = new();
        ShouldFail(
            await AskAsync(
                new HttpsQuestion(_credential, new CountedTries(), new SetClock(), () => new Instead(_ => unused))
            ),
            QuestionFailure.NoMemory
        );
    }

    /// <summary>The request can still be under way then, and nobody waits for it any more.</summary>
    [Fact]
    public async Task Ask_NoMemoryDuringTheRequest_CancelsIt()
    {
        CancellationToken seen = default;
        HttpsQuestion asks = Through(stop =>
        {
            seen = stop;
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
            throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
        });

        ShouldFail(await AskAsync(asks), QuestionFailure.NoMemory);

        seen.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>A caller can use one token for all its questions. None of those that are over may still hang on it.</summary>
    [Fact]
    public async Task Ask_ACallerThatStopsLater_IsNotHeardAnyMore()
    {
        CancellationToken seen = default;
        HttpsQuestion asks = Through(stop =>
        {
            seen = stop;
            return new HttpResponseMessage { Content = new StringContent(RangeText.Answer) };
        });
        using CancellationTokenSource caller = new();
        ShouldBeTheAnswer(await AskAsync(asks, caller.Token));

        await caller.CancelAsync();

        seen.IsCancellationRequested.ShouldBeFalse();
    }

    /// <summary>The exception is the program's own, and must not pass for a missing token (decision 0093, point 21).</summary>
    [Fact]
    public async Task Ask_TheStrategyThrows_HandsItsExceptionOn()
    {
        InvalidOperationException mistake = new("the program's mistake");
        HttpsQuestion asks = new(_credential, new ThrowingStrategy(mistake), _clock, static () =>
            throw new InvalidOperationException("Nothing is sent.")
        );

        RangeReply reply = await AskAsync(asks);

        ShouldFail(reply, QuestionFailure.NoToken);
        RequestEnd token = reply.Token.ShouldNotBeNull();
        token.Reason.ShouldBe(RequestEndReason.StrategyThrew);
        token.Exception.ShouldBeSameAs(mistake);
    }

    [Fact]
    public async Task Ask_NoToken_SaysSoAndSendsNothing()
    {
        await using StorageServer server = new(static _ => ServerAnswer.Of(200, RangeText.Answer));
        _credential.Fails = new InvalidOperationException("made up");

        ShouldFail(await AskAsync(To(server)), QuestionFailure.NoToken);

        server.Connections.ShouldBe(0);
    }

    [Fact]
    public async Task Ask_ACallerThatHadGivenUp_SendsNothing()
    {
        await using StorageServer server = new(static _ => ServerAnswer.Of(200, RangeText.Answer));

        CancellationToken stop = new(canceled: true);
        ShouldFail(await AskAsync(To(server), stop), QuestionFailure.GivenUp);
        // Also if there is something wrong with the question.
        ShouldFail(await To(server).AskAsync(new RangeQuestion("", "", "", ""), stop), QuestionFailure.GivenUp);

        (_credential.Calls, server.Connections).ShouldBe((0, 0));
    }

    [Fact]
    public async Task Ask_ACallerThatGivesUpDuringTheToken_HearsSo()
    {
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CountingCredential hangs = new() { HangsAfter = isAsked };
        await using StorageServer server = new(static _ => ServerAnswer.Of(200, RangeText.Answer));
        using CancellationTokenSource stop = new();
        Task<RangeReply> asking = AskAsync(To(server.Port, hangs), stop.Token);
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);

        await stop.CancelAsync();

        ShouldFail(await asking, QuestionFailure.GivenUp);
        server.Connections.ShouldBe(0);
    }

    [Fact]
    public async Task Ask_ACallerThatGivesUpWhileItConnects_HearsSo()
    {
        TaskCompletionSource connects = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HttpsQuestion asks = new(_credential, new CountedTries(), _clock, () =>
        {
            SocketsHttpHandler handler = HttpsQuestion.CreateHandler();
            handler.ConnectCallback = async (_, stop) =>
            {
                connects.SetResult();
                await new TaskCompletionSource().Task.WaitAsync(stop);
                throw new InvalidOperationException("Nobody ends this wait.");
            };
            return handler;
        });
        using CancellationTokenSource stop = new();
        Task<RangeReply> asking = AskAsync(asks, stop.Token);
        await connects.Task.WaitAsync(s_longEnough, Cancel);

        await stop.CancelAsync();

        ShouldFail(await asking, QuestionFailure.GivenUp);
    }

    /// <summary>The hub is asked and doesn't answer.</summary>
    [Fact]
    public async Task Ask_ACallerThatGivesUpBeforeTheAnswer_HearsSoAndLeaves()
    {
        TaskCompletionSource waits = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ServerAnswer late = ServerAnswer.Of(200, RangeText.Answer) with
        {
            KeepsOpen = true,
            SplitsHeaders = true,
            Before = () =>
            {
                isAsked.TrySetResult();
                return waits.Task;
            },
        };
        await using StorageServer server = new(_ => late);
        using CancellationTokenSource stop = new();
        Task<RangeReply> asking = AskAsync(To(server), stop.Token);
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);

        await stop.CancelAsync();

        ShouldFail(await asking, QuestionFailure.GivenUp);
        waits.SetResult();
        await server.LeftAsync(TimeSpan.FromSeconds(40), Cancel);
    }

    /// <summary>What has come is a whole answer. But nobody can know that before its end.</summary>
    [Fact]
    public async Task Ask_ACallerThatGivesUpInTheBody_HearsSo()
    {
        OddBody body = new(goesOn: false);
        using CancellationTokenSource stop = new();
        Task<RangeReply> asking = AskAsync(
            Through(_ => new HttpResponseMessage { Content = new StreamContent(body) }),
            stop.Token
        );
        await body.Waits.Task.WaitAsync(s_longEnough, Cancel);

        await stop.CancelAsync();

        ShouldFail(await asking, QuestionFailure.GivenUp);
        body.IsDisposed.ShouldBeTrue();
    }

    /// <summary>A mistake of the program's: it throws before each try.</summary>
    private sealed class ThrowingStrategy(Exception mistake) : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => throw mistake;

        public bool MaySend(RetryContext next) => throw mistake;

        public void Ended(RetryContext what, TryResult result) { }
    }
}
