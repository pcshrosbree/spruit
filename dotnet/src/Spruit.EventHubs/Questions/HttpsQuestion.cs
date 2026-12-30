using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using Azure.Core;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tokens;

namespace Spruit.EventHubs.Questions;

/// <summary>Asks a hub over HTTPS: one request at most for each question, on a connection of its own. The token is kept from one question to the next.</summary>
/// <remarks>
/// If a connection breaks before a byte of the answer, .NET can send the request again by itself, up to three times and on a new connection each time. We know of no
/// setting that turns that off. So there is no second connection here: whether there is another request is for the caller alone to say.
/// </remarks>
internal sealed class HttpsQuestion : IHubQuestion
{
    /// <summary>The version of the hub's interface, and how many seconds the hub may take.</summary>
    private const string Query = "?timeout=60&api-version=2015-01";

    private readonly HeldToken _held;
    private readonly TokenSource _tokens;
    private readonly Func<HttpMessageHandler> _createHandler;

    /// <param name="credential">The program's. It stays the program's.</param>
    /// <param name="strategy">Is asked before each call of the credential, and for nothing else here.</param>
    /// <param name="clock">Tells the time of day, by which a token ends.</param>
    public HttpsQuestion(TokenCredential credential, IRetryStrategy strategy, TimeProvider clock)
        : this(credential, strategy, clock, CreateHandler) { }

    /// <summary>For the tests: their hub is on this machine.</summary>
    /// <param name="credential">The program's.</param>
    /// <param name="strategy">Is asked before each call of the credential.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="createHandler">Gives what carries one request. It is disposed of with it.</param>
    internal HttpsQuestion(
        TokenCredential credential,
        IRetryStrategy strategy,
        TimeProvider clock,
        Func<HttpMessageHandler> createHandler
    )
    {
        _held = new HeldToken(clock);
        _tokens = new TokenSource(
            new CredentialCalls(credential, HubSignIn.Scope),
            _held,
            new StorageMemory(),
            strategy,
            clock
        );
        _createHandler = createHandler;
    }

    /// <summary>The settings that every HTTPS connection of Spruit has. A certificate is good only if .NET has found nothing wrong with it.</summary>
    /// <returns>What carries one request, and makes one connection for it.</returns>
    internal static SocketsHttpHandler CreateHandler()
    {
        SocketsHttpHandler handler = HttpsConnection.CreateHandler(
            static (_, _, _, errors) => errors == SslPolicyErrors.None,
            nameWasFound: static () => { }
        );
        handler.ConnectCallback = Once(handler.ConnectCallback!); // It is one of those settings.
        return handler;
    }

    /// <summary>
    /// Connects the first time, and refuses each further one. If .NET wants another connection, the first one has broken without an answer, and the exception says that.
    /// </summary>
    private static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> Once(
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect
    )
    {
        int connections = 0;
        return (connection, stop) =>
            Interlocked.Increment(ref connections) == 1
                ? connect(connection, stop)
                : ValueTask.FromException<Stream>(
                    new HttpIOException(HttpRequestError.ResponseEnded, "Only the caller asks again.")
                );
    }

    /// <inheritdoc/>
    public async Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
    {
        // Cancelled also if memory is lacking: something can then go on with nobody waiting for it.
        CancellationTokenSource? own = null;
        bool hasLeft = false;
        try
        {
#pragma warning disable CA2000, IDISP001 // Each way out of here disposes of it.
            own = CancellationTokenSource.CreateLinkedTokenSource(stop);
#pragma warning restore CA2000, IDISP001
            (RangeAnswer? answer, QuestionFailure failure) = await TryAsync(question, own.Token).ConfigureAwait(false);
            return answer is null
                ? new RangeReply(QuestionWay.Https, failure)
                : new RangeReply(QuestionWay.Https, answer);
        }
#pragma warning disable CA1031 // The task does not fail. An exception can hold any text, so only its kind goes on.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            bool lacksMemory = LackOfMemory.IsIn(failure);
            if (lacksMemory && own is not null)
            {
                hasLeft = true;
                HubSignIn.StopAndLetGo(own);
            }
            return new RangeReply(
                QuestionWay.Https,
                lacksMemory ? QuestionFailure.NoMemory
                    : stop.IsCancellationRequested ? QuestionFailure.GivenUp
                    : KindOf(failure)
            );
        }
        finally
        {
            if (!hasLeft)
            {
                own?.Dispose();
            }
        }
    }

    /// <returns>The answer. If there is none, why.</returns>
    /// <exception cref="HttpRequestException">There was no whole answer.</exception>
    /// <exception cref="IOException">The connection broke in the answer's body.</exception>
    /// <exception cref="OperationCanceledException">The caller has given up.</exception>
    /// <exception cref="UriFormatException">A name is too long for an address.</exception>
    /// <exception cref="NotSupportedException">Never: the body can be read.</exception>
    private async Task<(RangeAnswer? Answer, QuestionFailure Failure)> TryAsync(
        RangeQuestion question,
        CancellationToken stop
    )
    {
        if (stop.IsCancellationRequested)
        {
            return (null, QuestionFailure.GivenUp);
        }
        // Nothing goes out with a name that could mean something else to the hub.
        if (
            !HubSource.IsHost(question.Namespace)
            || !HubSource.IsName(question.Hub)
            || !HubSource.IsName(question.ConsumerGroup)
            || !HubSource.IsName(question.Partition)
        )
        {
            return (null, QuestionFailure.Other);
        }
        TokenFetch fetch = await _tokens.EnsureAsync(left: null, isAfterWait: false, stop).ConfigureAwait(false);
        if (!fetch.IsThere || _held.ForTry is not { } token)
        {
            return (
                null,
                fetch.LacksMemory ? QuestionFailure.NoMemory
                : stop.IsCancellationRequested ? QuestionFailure.GivenUp
                : QuestionFailure.NoToken
            );
        }
        using HttpMessageHandler handler = _createHandler();
        using HttpMessageInvoker sender = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, AddressOf(question))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Text);
        using HttpResponseMessage response = await sender.SendAsync(request, stop).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized)
        {
            // The next question fetches another one.
            _held.Refuse(token.Number);
        }
        if (KindOf(response.StatusCode) is { } refusal)
        {
            return (null, refusal);
        }
        return response.Version == HttpVersion.Version11
            ? (await ReadAsync(response.Content, question, stop).ConfigureAwait(false), QuestionFailure.InvalidAnswer)
            : (null, QuestionFailure.InvalidAnswer);
    }

    /// <exception cref="UriFormatException">A name is too long for an address.</exception>
    private static Uri AddressOf(RangeQuestion question) =>
        new(
            $"https://{question.Namespace}/{Uri.EscapeDataString(question.Hub)}/consumergroups/"
                + $"{Uri.EscapeDataString(question.ConsumerGroup)}/partitions/{Uri.EscapeDataString(question.Partition)}{Query}"
        );

    /// <summary>Reads the body up to its end, or to the first byte that is too many. What the hub says of its length is not asked.</summary>
    /// <returns>Null if it is no valid answer to this question.</returns>
    /// <exception cref="IOException">The connection broke before the end.</exception>
    /// <exception cref="OperationCanceledException">The caller has given up.</exception>
    /// <exception cref="NotSupportedException">Never: the body can be read.</exception>
    private static async Task<RangeAnswer?> ReadAsync(
        HttpContent content,
        RangeQuestion question,
        CancellationToken stop
    )
    {
        Stream body = await content.ReadAsStreamAsync(stop).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            byte[] bytes = new byte[RangeBody.MostBytes + 1];
            int length = await body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, stop)
                .ConfigureAwait(false);
            return RangeBody.Read(bytes.AsMemory(0, length), question);
        }
    }

    /// <summary>What a status means. Null for the one with an answer.</summary>
    private static QuestionFailure? KindOf(HttpStatusCode status) =>
        status switch
        {
            HttpStatusCode.OK => null,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => QuestionFailure.RightRefused,
            HttpStatusCode.NotFound => QuestionFailure.NotFound,
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => QuestionFailure.Busy,
            HttpStatusCode.InternalServerError => QuestionFailure.InternalError,
            _ => QuestionFailure.Other,
        };

    /// <summary>What it means that there was no whole answer.</summary>
    private static QuestionFailure KindOf(Exception failure) =>
        failure switch
        {
            HttpRequestException
            {
                InnerException: HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
            } => QuestionFailure.BrokenOff,
            HttpRequestException
            {
                HttpRequestError: HttpRequestError.NameResolutionError
                    or HttpRequestError.ConnectionError
                    or HttpRequestError.SecureConnectionError
            } => QuestionFailure.NoConnection,
            HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded }
            or HttpRequestException { InnerException: IOException, HttpRequestError: HttpRequestError.Unknown }
            or HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } => QuestionFailure.BrokenOff,
            HttpRequestException
            {
                HttpRequestError: HttpRequestError.InvalidResponse or HttpRequestError.ConfigurationLimitExceeded
            }
            or HttpIOException => QuestionFailure.InvalidAnswer,
            IOException => QuestionFailure.BrokenOff,
            _ => QuestionFailure.Other,
        };
}
