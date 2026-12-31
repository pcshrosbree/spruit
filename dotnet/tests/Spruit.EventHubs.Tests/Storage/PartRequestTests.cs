using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>A part of a file comes whole and right, or the request says how much of it is there.</summary>
public sealed class PartRequestTests
{
    private const string Tag = "0x8D";
    private const int FileLength = 40;
    private const int From = 5;
    private const int Count = 10;

    private static readonly Uri s_address = new("https://account.example/files");

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static readonly byte[] s_file = [.. Enumerable.Range(0, FileLength).Select(place => (byte)(place + 1))];

    /// <summary>With this, storage demands another token.</summary>
    private const string Demand =
        "WWW-Authenticate: Bearer authorization_uri=https://login.example/00000000-0000-0000-0000-00000000002a/oauth2/authorize resource_id=https://storage.azure.com\r\n";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Allows so many tries, without a wait, and notes how each one ended.</summary>
    private sealed class Tries(int most) : IRetryStrategy
    {
        public Action<TryResult>? InEnded { get; init; }

        public ConcurrentQueue<TryResult> Results { get; } = [];

        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries < most ? TimeSpan.Zero : null;

        public void Ended(RetryContext what, TryResult result)
        {
            Results.Enqueue(result);
            InEnded?.Invoke(result);
        }
    }

    private static FilePart PartOf(int from, int count, string tag = Tag) =>
        new(EntryAddress.Of(s_address, "a.avro").ShouldNotBeNull(), tag, FileLength, from, count);

    private static Task<PartResult> RunAsync(
        StorageContainer container,
        Memory<byte> into,
        IRetryStrategy strategy,
        TimeProvider? clock = null,
        TimeSpan? limit = null,
        int from = From,
        string tag = Tag,
        Func<StorageWork<int>, IRequestWork<StorageAnswer<int>>>? around = null,
        CancellationToken? program = null
    ) =>
        PartRequest
            .RunAsync(
                container,
                PartOf(from, into.Length, tag),
                into,
                strategy,
                new StorageMemory(),
                limit,
                clock ?? TimeProvider.System,
                program ?? Cancel,
                around
            )
            .WaitAsync(s_longEnough, Cancel);

    /// <summary>What came of a request.</summary>
    /// <param name="Result">What the reader gets.</param>
    /// <param name="Into">The memory that it has lent.</param>
    /// <param name="Requests">What the server has seen.</param>
    /// <param name="Heard">What the strategy has heard of each try.</param>
    private sealed record Came(
        PartResult Result,
        byte[] Into,
        IReadOnlyList<ServerRequest> Requests,
        IReadOnlyList<TryResult> Heard
    )
    {
        public IEnumerable<string> Ranges => Requests.Select(request => request.Headers["x-ms-range"]);

        public AnswerFault? Fault => Result.Request.HasAnswer(out StorageAnswer<int> answer) ? answer.Fault : null;
    }

    /// <summary>Asks a server for ten bytes of a file, from the sixth on.</summary>
    /// <param name="answer">Gets the request and its number, from one on.</param>
    /// <param name="tries">How many the strategy allows.</param>
    /// <param name="count">How many bytes are asked for.</param>
    /// <param name="tag">The file's ETag in the listing.</param>
    /// <param name="around">A layer for faults.</param>
    private static async Task<Came> AskAsync(
        Func<ServerRequest, int, ServerAnswer?> answer,
        int tries = 2,
        int count = Count,
        string tag = Tag,
        Func<StorageWork<int>, IRequestWork<StorageAnswer<int>>>? around = null
    )
    {
        int number = 0;
        await using StorageServer server = new(request => answer(request, Interlocked.Increment(ref number)));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        byte[] into = new byte[count];
        Tries strategy = new(tries);
        PartResult result = await RunAsync(container, into, strategy, tag: tag, around: around);
        // Each of them, and not only the first: a further one could get bytes of another version.
        server.Requests.ShouldAllBe(request => request.Headers["If-Match"] == $"\"{tag}\"");
        return new Came(result, into, server.Requests, [.. strategy.Results]);
    }

    /// <summary>The first and the last byte that a request asks for.</summary>
    private static (int First, int Last) RangeOf(string header)
    {
        string[] ends = header["bytes=".Length..].Split('-');
        return (int.Parse(ends[0], CultureInfo.InvariantCulture), int.Parse(ends[1], CultureInfo.InvariantCulture));
    }

    private static string Head(int first, int last, string tag = Tag) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"ETag: \"{tag}\"\r\nContent-Range: bytes {first}-{last}/{FileLength}\r\n"
        );

    /// <summary>The right answer to a request.</summary>
    private static ServerAnswer Good(ServerRequest request, string tag = Tag)
    {
        (int first, int last) = RangeOf(request.Headers["x-ms-range"]);
        return new ServerAnswer(206, [s_file[first..(last + 1)]], Head(first, last, tag));
    }

    /// <summary>All headers are right. So many bytes come, and then the connection closes.</summary>
    private static ServerAnswer BreaksOffAfter(ServerRequest request, int count)
    {
        (int first, int last) = RangeOf(request.Headers["x-ms-range"]);
        string length = string.Create(CultureInfo.InvariantCulture, $"Content-Length: {last - first + 1}\r\n");
        return new ServerAnswer(206, [s_file[first..(first + count)]], Head(first, last) + length, GivesLength: false);
    }

    /// <summary>A body in one chunk, with the chunk that ends it or without.</summary>
    private static ServerAnswer InAChunk(ServerRequest request, ReadOnlySpan<byte> bytes, bool ends)
    {
        (int first, int last) = RangeOf(request.Headers["x-ms-range"]);
        string size = string.Create(CultureInfo.InvariantCulture, $"{bytes.Length:x}\r\n");
        byte[] body = [.. Encoding.ASCII.GetBytes(size), .. bytes, .. "\r\n"u8, .. ends ? "0\r\n\r\n"u8 : ""u8];
        return new ServerAnswer(206, [body], Head(first, last) + "Transfer-Encoding: chunked\r\n", GivesLength: false);
    }

    private static void ShouldBeWhole(Came came, int count = Count)
    {
        (came.Fault, came.Result.BytesFromTheStart).ShouldBe((null, count));
        came.Result.Request.HasAnswer(out _).ShouldBeTrue();
        came.Into.ShouldBe(s_file[From..(From + count)]);
    }

    [Fact]
    public async Task RunAsync_PartOfAFile_ComesWholeWithOneRequest()
    {
        Came came = await AskAsync((request, _) => Good(request));

        ShouldBeWhole(came);
        ServerRequest request = came.Requests.ShouldHaveSingleItem();
        request.Target.ShouldBe("/files/a.avro");
        request.Headers["x-ms-range"].ShouldBe("bytes=5-14");
        request.Headers["If-Match"].ShouldBe("\"0x8D\"");
        came.Heard.ShouldBe([TryResult.Answered]);
    }

    /// <summary>Storage would put a frame around the bytes, or count a sum over them that nobody looks at.</summary>
    [Fact]
    public async Task RunAsync_PartOfAFile_AsksForNoChecksum()
    {
        Came came = await AskAsync((request, _) => Good(request));

        came.Requests.ShouldHaveSingleItem()
            .Headers.Keys.ShouldNotContain(name =>
                name.Contains("structured", StringComparison.OrdinalIgnoreCase)
                || name.Contains("md5", StringComparison.OrdinalIgnoreCase)
                || name.Contains("crc64", StringComparison.OrdinalIgnoreCase)
            );
    }

    /// <summary>Without its quotes, a star would mean any version of the file.</summary>
    [Fact]
    public async Task RunAsync_ListedETagIsAStar_GoesOutInQuotes()
    {
        Came came = await AskAsync((request, _) => Good(request, "*"), tag: "*");

        came.Requests.ShouldHaveSingleItem().Headers["If-Match"].ShouldBe("\"*\"");
        ShouldBeWhole(came);
    }

    [Fact]
    public async Task RunAsync_AnswerBreaksOff_TheNextTryAsksForTheRest()
    {
        Came came = await AskAsync((request, number) => number == 1 ? BreaksOffAfter(request, 4) : Good(request));

        ShouldBeWhole(came);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=9-14"]);
        came.Heard.ShouldBe([TryResult.Failed, TryResult.Answered]);
        came.Result.Request.End.LastFailure.ShouldBe(RetryFailure.BrokenOff);
    }

    [Fact]
    public async Task RunAsync_NoTryBringsTheRest_SaysHowMuchIsThere()
    {
        Came came = await AskAsync((request, _) => BreaksOffAfter(request, 3));

        (came.Result.Request.End.Reason, came.Result.BytesFromTheStart).ShouldBe((RequestEndReason.GivenUp, 6));
        came.Into[..6].ShouldBe(s_file[From..(From + 6)]);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=8-14"]);
    }

    /// <summary>The header says that fewer bytes come than the range names, and so it is.</summary>
    [Fact]
    public async Task RunAsync_LengthInTheHeaderIsLessThanTheRange_AsksForTheRest()
    {
        Came came = await AskAsync(
            (request, number) => number == 1 ? new ServerAnswer(206, [s_file[5..7]], Head(5, 14)) : Good(request)
        );

        ShouldBeWhole(came);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=7-14"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_AnswerWithoutALength_ComesWhole(bool isInAChunk)
    {
        Came came = await AskAsync(
            (request, _) =>
                isInAChunk
                    ? InAChunk(request, s_file.AsSpan(From, Count), ends: true)
                    : Good(request) with
                    {
                        GivesLength = false,
                    }
        );

        ShouldBeWhole(came);
        came.Requests.Count.ShouldBe(1);
    }

    /// <summary>All bytes are there, but not the end of the answer. One more could follow, so the last one is asked for again.</summary>
    [Theory]
    [InlineData(Count, "bytes=14-14")]
    [InlineData(1, "bytes=5-5")]
    public async Task RunAsync_BreaksOffBehindTheLastByte_AsksForThatOneAgain(int count, string again)
    {
        Came came = await AskAsync(
            (request, number) =>
                number == 1 ? InAChunk(request, s_file.AsSpan(From, count), ends: false) : Good(request),
            count: count
        );

        ShouldBeWhole(came, count);
        came.Ranges.Last().ShouldBe(again);
        came.Requests.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(Count)]
    [InlineData(1)]
    public async Task RunAsync_OneByteTooMany_NoneCounts(int count)
    {
        Came came = await AskAsync(
            (request, _) => InAChunk(request, s_file.AsSpan(From, count + 1), ends: true),
            count: count
        );

        (came.Fault, came.Result.BytesFromTheStart).ShouldBe((AnswerFault.NotWhatWasAsked, 0));
        came.Heard.ShouldBe([TryResult.Answered]);
    }

    /// <summary>
    /// Spruit goes by the range and by the bytes (ITEM-24). The library reads more headers than that, and refuses an answer in which one of them makes no sense to it.
    /// </summary>
    [Fact]
    public async Task RunAsync_HeaderThatDecidesNothingIsBroken_ThePartCounts()
    {
        Came came = await AskAsync(
            (_, _) => new ServerAnswer(206, [s_file[5..15]], Head(5, 14) + "Last-Modified: lately\r\n")
        );

        ShouldBeWhole(came);
        came.Heard.ShouldBe([TryResult.Answered]);
        came.Requests.Count.ShouldBe(1);
    }

    /// <summary>Whoever asks Microsoft about a request needs its id.</summary>
    [Fact]
    public async Task RunAsync_WholePart_KeepsTheIdOfTheRequest()
    {
        const string Id = "00000000-0000-0000-0000-00000000002a";
        Came came = await AskAsync(
            (_, _) => new ServerAnswer(206, [s_file[5..15]], Head(5, 14) + $"x-ms-request-id: {Id}\r\n")
        );

        came.Result.Request.HasAnswer(out StorageAnswer<int> answer).ShouldBeTrue();
        answer.Head!.Value.RequestId.ShouldBe(Guid.Parse(Id));
    }

    /// <summary>
    /// Whole means that the last byte and the end of the answer have come. Without that, an answer with the right status, ETag and range has broken off, whatever its other headers are.
    /// </summary>
    [Fact]
    public async Task RunAsync_HeaderIsBrokenAndTheAnswerBreaksOff_TheNextTryAsksForTheRest()
    {
        Came came = await AskAsync(
            (request, number) =>
                number == 1
                    ? BreaksOffAfter(request, 4) with
                    {
                        Headers = BreaksOffAfter(request, 4).Headers + "Last-Modified: lately\r\n",
                    }
                    : Good(request)
        );

        ShouldBeWhole(came);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=9-14"]);
        came.Heard.ShouldBe([TryResult.Failed, TryResult.Answered]);
    }

    /// <summary>The status and the code decide, as Spruit has read them, and not what the library makes of the answer.</summary>
    [Theory]
    [InlineData(404, "BlobNotFound", nameof(AnswerFault.Gone))]
    [InlineData(412, "ConditionNotMet", nameof(AnswerFault.Changed))]
    public async Task RunAsync_StorageRefusesWithABrokenHeader_SaysWhatItMeans(int status, string code, string fault)
    {
        Came came = await AskAsync(
            (_, _) => ServerAnswer.Of(status, headers: $"x-ms-error-code: {code}\r\nLast-Modified: lately\r\n")
        );

        (came.Fault?.ToString(), came.Result.BytesFromTheStart).ShouldBe((fault, 0));
        came.Heard.ShouldBe([TryResult.Answered]);
    }

    /// <summary>The headers of an answer whose ten bytes are the right ones.</summary>
    [Theory]
    [InlineData(206, "ETag: \"0x8E\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.Changed))]
    [InlineData(206, "ETag: \"0x8d\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.Changed))]
    [InlineData(
        206,
        "ETag: \"0x8E\"\r\nContent-Range: bytes 5-14/40\r\nx-ms-structured-body: XSM/1.0; properties=crc64\r\n",
        nameof(AnswerFault.Changed)
    )]
    [InlineData(
        206,
        "ETag: \"0x8D\"\r\nContent-Range: bytes 5-14/40\r\nx-ms-structured-body: XSM/1.0; properties=crc64\r\n",
        nameof(AnswerFault.NotWhatWasAsked)
    )]
    [InlineData(206, "ETag: W/\"0x8D\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: W/\"0x8E\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(200, "ETag: \"0x8E\"\r\n", nameof(AnswerFault.Changed))]
    [InlineData(206, "ETag: \"0x8E\"\r\nContent-Range: bytes 4-13/41\r\n", nameof(AnswerFault.Changed))]
    [InlineData(200, "ETag: \"0x8D\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(203, "ETag: \"0x8D\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "Content-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: 0x8D\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: 0x8E\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x 8E\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8E\"0x8E\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"\"\r\nContent-Range: bytes 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(
        206,
        "ETag: \"0x8D\"\r\nETag: \"0x8D\"\r\nContent-Range: bytes 5-14/40\r\n",
        nameof(AnswerFault.NotWhatWasAsked)
    )]
    [InlineData(
        206,
        "ETag: \"0x8D\"\r\nETag: \"0x8E\"\r\nContent-Range: bytes 5-14/40\r\n",
        nameof(AnswerFault.NotWhatWasAsked)
    )]
    [InlineData(
        206,
        "ETag: \"0x8D\"\r\nContent-Range: bytes 5-14/40\r\nContent-Range: bytes 5-14/40\r\n",
        nameof(AnswerFault.NotWhatWasAsked)
    )]
    [InlineData(206, "ETag: \"0x8D\"\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8D\"\r\nContent-Range: items 5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8D\"\r\nContent-Range: bytes 5 to 14\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8D\"\r\nContent-Range: bytes 6-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8D\"\r\nContent-Range: bytes 5-13/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8D\"\r\nContent-Range: bytes 5-15/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8D\"\r\nContent-Range: bytes 5-14/41\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8D\"\r\nContent-Range: bytes +5-14/40\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(206, "ETag: \"0x8D\"\r\nContent-Range: bytes 5-14/\r\n", nameof(AnswerFault.NotWhatWasAsked))]
    [InlineData(
        206,
        "ETag: \"0x8D\"\r\nContent-Range: bytes 5-18446744073709551630/40\r\n",
        nameof(AnswerFault.NotWhatWasAsked)
    )]
    public async Task RunAsync_HeadersAreWrong_NoneOfTheBytesCounts(int status, string headers, string fault)
    {
        Came came = await AskAsync((_, _) => new ServerAnswer(status, [s_file[5..15]], headers));

        (came.Fault?.ToString(), came.Result.BytesFromTheStart).ShouldBe((fault, 0));
        came.Into.ShouldBe(new byte[Count]);
        came.Heard.ShouldBe([TryResult.Answered]);
        came.Requests.Count.ShouldBe(1);
    }

    /// <summary>A star stands for a length that the server does not know. It names no other one.</summary>
    [Fact]
    public async Task RunAsync_LengthOfTheWholeFileIsAStar_ComesWhole()
    {
        Came came = await AskAsync(
            (_, _) => new ServerAnswer(206, [s_file[5..15]], "ETag: \"0x8D\"\r\nContent-Range: bytes 5-14/*\r\n")
        );

        ShouldBeWhole(came);
    }

    /// <summary>The first try has brought four bytes, and those are of the version that was listed.</summary>
    [Fact]
    public async Task RunAsync_WrongAnswerAfterOneThatBrokeOff_TheEarlierBytesStay()
    {
        Came came = await AskAsync(
            (request, number) => number == 1 ? BreaksOffAfter(request, 4) : Good(request, "0x8E")
        );

        (came.Fault, came.Result.BytesFromTheStart).ShouldBe((AnswerFault.Changed, 4));
        came.Into[..4].ShouldBe(s_file[5..9]);
    }

    /// <summary>Only the end of the second answer shows that it is wrong. Its own bytes go back, and no others.</summary>
    [Fact]
    public async Task RunAsync_OneByteTooManyAfterATryThatBrokeOff_TheEarlierBytesStay()
    {
        Came came = await AskAsync(
            (request, number) =>
                number == 1
                    ? BreaksOffAfter(request, 4)
                    : InAChunk(request, s_file.AsSpan(From + 4, Count - 4 + 1), ends: true)
        );

        (came.Fault, came.Result.BytesFromTheStart).ShouldBe((AnswerFault.NotWhatWasAsked, 4));
        came.Into[..4].ShouldBe(s_file[From..(From + 4)]);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=9-14"]);
        came.Heard.ShouldBe([TryResult.Failed, TryResult.Answered]);
    }

    /// <summary>All bytes are there and right, but nobody can say where such an answer ends.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("ten")]
    [InlineData("00000000000000000010")]
    [InlineData("9223372036854775808")]
    public async Task RunAsync_LengthIsNoNumber_AsksForAllOfItAgain(string length)
    {
        Came came = await AskAsync(
            (request, number) =>
                number == 1
                    ? new ServerAnswer(
                        206,
                        [s_file[5..15]],
                        Head(5, 14) + $"Content-Length: {length}\r\n",
                        GivesLength: false
                    )
                    : Good(request)
        );

        ShouldBeWhole(came);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=5-14"]);
        came.Heard.ShouldBe([TryResult.Failed, TryResult.Answered]);
        came.Result.Request.End.LastFailure.ShouldBe(RetryFailure.BrokenOff);
    }

    /// <summary>It goes before all else that the answer says. Rust's client mostly does not hand such an answer on, so nobody would know there.</summary>
    [Theory]
    [InlineData(206, "ETag: \"0x8E\"\r\nContent-Range: bytes 5-14/40\r\n")]
    [InlineData(200, "ETag: \"0x8D\"\r\n")]
    [InlineData(404, "x-ms-error-code: BlobNotFound\r\n")]
    [InlineData(412, "x-ms-error-code: ConditionNotMet\r\n")]
    public async Task RunAsync_LengthIsNoNumberAndTheAnswerSaysMore_AsksAgain(int status, string headers)
    {
        Came came = await AskAsync(
            (request, number) =>
                number == 1
                    ? new ServerAnswer(status, [s_file[5..15]], headers + "Content-Length: ten\r\n", GivesLength: false)
                    : Good(request)
        );

        ShouldBeWhole(came);
        came.Heard.ShouldBe([TryResult.Failed, TryResult.Answered]);
    }

    /// <summary>A header that is there more than once is no better than its worst value. What the answer says of the file doesn't count.</summary>
    [Theory]
    [InlineData("Content-Length: ten\r\nContent-Length: ten\r\n")]
    [InlineData("Content-Length: \r\nContent-Length: \r\n")]
    public async Task RunAsync_NoneOfTheLengthsIsANumber_AsksAgain(string lengths)
    {
        Came came = await AskAsync(
            (request, number) =>
                number == 1
                    ? new ServerAnswer(404, [], "x-ms-error-code: BlobNotFound\r\n" + lengths, GivesLength: false)
                    : Good(request)
        );

        ShouldBeWhole(came);
        came.Heard.ShouldBe([TryResult.Failed, TryResult.Answered]);
        came.Result.Request.End.LastFailure.ShouldBe(RetryFailure.BrokenOff);
    }

    /// <summary>
    /// Nobody has seen the 401 then. So the library does not ask for another token in the middle of the try, and the one that is there stays.
    /// </summary>
    [Fact]
    public async Task RunAsync_LengthIsNoNumberInADemandToSignIn_KeepsTheToken()
    {
        await using StorageServer server = new(_ => new ServerAnswer(
            401,
            [],
            Demand + "Content-Length: ten\r\n",
            GivesLength: false
        ));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);

        PartResult result = await RunAsync(container, new byte[Count], new Tries(1));

        result.Request.HasAnswer(out _).ShouldBeFalse();
        result.Request.End.LastFailure.ShouldBe(RetryFailure.BrokenOff);
        server.Requests.Count.ShouldBe(1);
        signIn.IsValid.ShouldBeTrue();
    }

    /// <summary>Storage was busy, but nobody has seen that. So the strategy does not hear of it, nor of the wait.</summary>
    [Fact]
    public async Task RunAsync_LengthIsNoNumberInABusyAnswer_TellsOfNoStatusAndNoWait()
    {
        await using StorageServer server = new(_ => new ServerAnswer(
            503,
            [],
            "Retry-After: 30\r\nContent-Length: ten\r\n",
            GivesLength: false
        ));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        NotesQuestions strategy = new();

        await RunAsync(container, new byte[Count], strategy);

        RetryContext last = strategy.Asked.Last();
        (last.FailedTries, last.LastFailure, last.HttpStatus, last.RequestedWait).ShouldBe(
            (1, RetryFailure.BrokenOff, null, null)
        );
    }

    /// <summary>Allows one try, and notes what it was asked.</summary>
    private sealed class NotesQuestions : IRetryStrategy
    {
        public ConcurrentQueue<RetryContext> Asked { get; } = [];

        public TimeSpan? WaitBefore(RetryContext next)
        {
            Asked.Enqueue(next);
            return next.FailedTries == 0 ? TimeSpan.Zero : null;
        }
    }

    /// <summary>What comes on the connection after such an answer could be its rest, or the next one.</summary>
    [Theory]
    [InlineData(206)]
    [InlineData(404)]
    [InlineData(401)]
    public async Task RunAsync_LengthIsNoNumberAndTheServerKeepsTheConnection_ClosesIt(int status)
    {
        int number = 0;
        await using StorageServer server = new(request =>
            Interlocked.Increment(ref number) == 1
                ? new ServerAnswer(
                    status,
                    [s_file[5..15]],
                    Head(5, 14) + "Content-Length: ten\r\n",
                    GivesLength: false,
                    KeepsOpen: true
                )
                : Good(request)
        );
        using HttpClient connection = ToServer.ClientThatHolds(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        PartResult result = await RunAsync(container, new byte[Count], new Tries(2));

        result.BytesFromTheStart.ShouldBe(Count);
        await server.LeftAsync(s_longEnough, Cancel);
        server.Requests.Select(request => request.Connection).ShouldBe([1, 2]);
    }

    /// <summary>The chunks say where the answer ends.</summary>
    [Fact]
    public async Task RunAsync_LengthIsNoNumberButTheBodyComesInChunks_ThePartCounts()
    {
        Came came = await AskAsync(
            (request, _) =>
            {
                ServerAnswer answer = InAChunk(request, s_file.AsSpan(From, Count), ends: true);
                return answer with { Headers = answer.Headers + "Content-Length: ten\r\n" };
            }
        );

        ShouldBeWhole(came);
        came.Requests.Count.ShouldBe(1);
    }

    /// <summary>
    /// With no more digits than the greatest number can have, zeros in front change nothing. .NET's client writes a length anew once it has read it, without the zeros, so no
    /// server can show this.
    /// </summary>
    [Fact]
    public async Task RunAsync_LengthHasZerosInFront_ThePartCounts()
    {
        using Stands network = new(request => RightWith(request, bytes =>
            {
#pragma warning disable CA2000 // Whoever gets the answer disposes of it.
                ByteArrayContent body = new(bytes);
#pragma warning restore CA2000
                body.Headers.TryAddWithoutValidation("Content-Length", "0000000000000000010").ShouldBeTrue();
                return body;
            }));
        using HttpClient connection = new(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        PartResult result = await RunAsync(container, new byte[Count], new Tries(1));

        (result.Request.HasAnswer(out _), result.BytesFromTheStart).ShouldBe((true, Count));
    }

    /// <summary>What an answer without success means for the file.</summary>
    [Theory]
    [InlineData(412, "ConditionNotMet", nameof(AnswerFault.Changed))]
    [InlineData(412, "BlobNotFound", nameof(AnswerFault.Changed))]
    [InlineData(412, "BlobArchived", nameof(AnswerFault.InArchiveTier))]
    [InlineData(409, "BlobArchived", nameof(AnswerFault.InArchiveTier))]
    [InlineData(403, "BlobArchived", nameof(AnswerFault.InArchiveTier))]
    [InlineData(404, "BlobNotFound", nameof(AnswerFault.Gone))]
    [InlineData(404, "BlobArchived", nameof(AnswerFault.InArchiveTier))]
    [InlineData(404, "ContainerNotFound", nameof(AnswerFault.Refused))]
    [InlineData(404, "ResourceNotFound", nameof(AnswerFault.Refused))]
    [InlineData(404, "", nameof(AnswerFault.Refused))]
    [InlineData(409, "BlobNotFound", nameof(AnswerFault.Refused))]
    [InlineData(409, "BlobBeingRehydrated", nameof(AnswerFault.Refused))]
    [InlineData(403, "AuthorizationFailure", nameof(AnswerFault.Refused))]
    [InlineData(416, "InvalidRange", nameof(AnswerFault.Refused))]
    public async Task RunAsync_StorageRefuses_SaysWhatItMeans(int status, string code, string fault)
    {
        Came came = await AskAsync((_, _) => ServerAnswer.Of(status, headers: $"x-ms-error-code: {code}\r\n"));

        (came.Fault?.ToString(), came.Result.BytesFromTheStart).ShouldBe((fault, 0));
        came.Heard.ShouldBe([TryResult.Answered]);
        came.Requests.Count.ShouldBe(1);
    }

    /// <summary>
    /// These answers have a meaning of their own for a part of a file alone. For a page of a listing, each stays a refusal. So it is for the question about a folder, but for a 404: that says that the entry has gone.
    /// </summary>
    [Theory]
    [InlineData(412, "ConditionNotMet", nameof(AnswerFault.Refused))]
    [InlineData(404, "BlobNotFound", nameof(AnswerFault.Gone))]
    [InlineData(409, "BlobArchived", nameof(AnswerFault.Refused))]
    public async Task AskAsync_OtherRequestsGetTheSameAnswer_ItMeansSomethingElse(
        int status,
        string code,
        string ofFolder
    )
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(status, headers: $"x-ms-error-code: {code}\r\n"));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        TryAnswer<StorageAnswer<ListingPage>> page = await container
            .ListAsync("", null, null, new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);
        TryAnswer<StorageAnswer<EntryProperties>> folder = await container
            .PropertiesAsync(container.AddressOf("a.avro").ShouldNotBeNull(), new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        (page.Answer.Fault, folder.Answer.Fault?.ToString()).ShouldBe((AnswerFault.Refused, ofFolder));
    }

    /// <summary>After these another try can help, whatever the code says.</summary>
    [Theory]
    [InlineData(408, RetryFailure.ServerError)]
    [InlineData(429, RetryFailure.Busy)]
    [InlineData(500, RetryFailure.ServerError)]
    [InlineData(502, RetryFailure.ServerError)]
    [InlineData(503, RetryFailure.Busy)]
    [InlineData(504, RetryFailure.ServerError)]
    internal async Task RunAsync_StorageIsBusyAndNamesTheArchiveTier_IsTriedAgain(int status, RetryFailure failure)
    {
        Came came = await AskAsync(
            (request, number) =>
                number == 1 ? ServerAnswer.Of(status, headers: "x-ms-error-code: BlobArchived\r\n") : Good(request)
        );

        ShouldBeWhole(came);
        came.Result.Request.End.LastFailure.ShouldBe(failure);
    }

    /// <summary>A 401 speaks of the token, also with a code for something else. So the token is dropped, and the next request needs another one.</summary>
    [Fact]
    public async Task RunAsync_TokenIsRefusedAndTheArchiveTierIsNamed_DropsTheToken()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(401, headers: "x-ms-error-code: BlobArchived\r\n"));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);

        PartResult result = await RunAsync(container, new byte[Count], new Tries(1));

        result.Request.HasAnswer(out StorageAnswer<int> answer).ShouldBeTrue();
        answer.Fault.ShouldBe(AnswerFault.Refused);
        signIn.IsValid.ShouldBeFalse();
    }

    /// <summary>Storage demands another token in the middle of a try. The second request asks for the same bytes of the same version.</summary>
    [Fact]
    public async Task RunAsync_StorageDemandsASignIn_AsksForTheSameAgainInOneTry()
    {
        Came came = await AskAsync(
            (request, number) => number == 1 ? ServerAnswer.Of(401, headers: Demand) : Good(request),
            tries: 1
        );

        ShouldBeWhole(came);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=5-14"]);
        came.Heard.ShouldBe([TryResult.Answered]);
    }

    /// <summary>The strategy throws when it hears of the answer. Then nobody may use that, and only the bytes of the earlier try are left.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 4)]
    public async Task RunAsync_StrategyThrowsAfterTheAnswer_ItsBytesDoNotCount(bool breaksOffFirst, int left)
    {
        int number = 0;
        await using StorageServer server = new(request =>
            breaksOffFirst && Interlocked.Increment(ref number) == 1 ? BreaksOffAfter(request, 4) : Good(request)
        );
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        Tries strategy = new(most: 2)
        {
            InEnded = result =>
            {
                if (result is TryResult.Answered)
                {
                    throw new TimeZoneNotFoundException();
                }
            },
        };

        PartResult result = await RunAsync(container, new byte[Count], strategy);

        (result.Request.End.Reason, result.BytesFromTheStart).ShouldBe((RequestEndReason.StrategyThrew, left));
    }

    /// <summary>The strategy throws when it hears of a try that broke off. The bytes of that one are good.</summary>
    [Fact]
    public async Task RunAsync_StrategyThrowsAfterATryThatBrokeOff_ItsBytesCount()
    {
        await using StorageServer server = new(request => BreaksOffAfter(request, 4));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        Tries strategy = new(most: 2) { InEnded = _ => throw new TimeZoneNotFoundException() };

        PartResult result = await RunAsync(container, new byte[Count], strategy);

        (result.Request.End.Reason, result.BytesFromTheStart).ShouldBe((RequestEndReason.StrategyThrew, 4));
    }

    [Theory]
    [InlineData(-1, Count, Count, "part")]
    [InlineData(FileLength - Count + 1, Count, Count, "part")]
    [InlineData(0, 0, 0, "part")]
    [InlineData(0, Count, Count - 1, "into")]
    [InlineData(0, Count, Count + 1, "into")]
    public async Task RunAsync_PartOutsideTheFileOrOtherMemory_Throws(int from, int count, int memory, string wrong)
    {
        using Stands network = new(_ => throw new HttpRequestException());
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        ArgumentException exception = await Should.ThrowAsync<ArgumentException>(() =>
            PartRequest.RunAsync(
                container,
                PartOf(from, count),
                new byte[memory],
                new Tries(1),
                new StorageMemory(),
                limit: null,
                TimeProvider.System,
                Cancel
            )
        );

        exception.ParamName.ShouldBe(wrong);
    }

    /// <summary>A length below zero. If it only were subtracted from, it would become a very large one.</summary>
    [Fact]
    public async Task RunAsync_LengthOfTheFileBelowZero_Throws()
    {
        using Stands network = new(_ => throw new HttpRequestException());
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        ArgumentException exception = await Should.ThrowAsync<ArgumentException>(() =>
            PartRequest.RunAsync(
                container,
                PartOf(0, 1) with
                {
                    FileLength = long.MinValue,
                },
                new byte[1],
                new Tries(1),
                new StorageMemory(),
                limit: null,
                TimeProvider.System,
                Cancel
            )
        );

        exception.ParamName.ShouldBe("part");
    }

    /// <summary>A connection that is kept remembers its last try. The caller's memory must not hang on that.</summary>
    [Fact]
    public void Ends_TryForAPart_LetsGoOfThePart()
    {
        PartProgress progress = new(new byte[Count]);
        progress.TryTakePiece(out _).ShouldBeTrue();
        SilenceCount report = new();
        StorageTry current = new(RequestKind.ReadFile, report)
        {
            Part = new PartBody(PartOf(From, Count), progress.Begin(), report),
        };
        current.Part.ShouldNotBeNull();

        current.Ends();

        current.Part.ShouldBeNull();
    }

    /// <summary>A request that has failed while its only read hangs.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> FailedAsync(StorageContainer container)
    {
        byte[] into = new byte[Count];
        await Should.ThrowAsync<TimeZoneNotFoundException>(() =>
            RunAsync(container, into, new Tries(1), around: static work => new Fails(work))
        );
        return new WeakReference(into);
    }

    /// <summary>The read can go on for ever, and has its try with it. The request has taken the caller's memory back from that all the same.</summary>
    [Fact]
    public async Task RunAsync_FailsWhileAReadHangs_LetsGoOfTheCallersMemory()
    {
        List<Hangs> bodies = [];
        using Stands network = new(request => RightWith(request, bytes =>
            {
                bodies.Add(new Hangs(bytes, gives: 3));
                return new StreamContent(bodies[^1]);
            }));
        using HttpClient connection = StorageConnection.CreateClient(network);
        // In a method of its own, so that nothing here holds the memory.
        WeakReference into = await FailedAsync(await SignedIn.ContainerAsync(s_address, connection));

        // The thread on which the request has ended can still be at that: .NET lets go of an async method's values only after it has told whoever waits. So one look isn't
        // enough. If something held the memory for good, this would end with its limit.
        await SignInStage.UntilAsync(() =>
        {
            GC.Collect();
            return !into.IsAlive;
        });
        await bodies.ShouldHaveSingleItem().GoOnAsync();
    }

    /// <summary>The same for the part, after a whole request, whether the try has brought its bytes or failed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_TryIsOver_LetsGoOfThePart(bool isGood)
    {
        StorageTry? current = null;
        bool hadPart = false;
        using Stands network = new(request =>
        {
            current = StorageTry.OnItsWay;
            hadPart = current?.Part is not null;
            return isGood ? RightWith(request, static bytes => new ByteArrayContent(bytes)) : throw new IOException();
        });
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        PartResult result = await RunAsync(container, new byte[Count], new Tries(1));

        result.BytesFromTheStart.ShouldBe(isGood ? Count : 0);
        hadPart.ShouldBeTrue();
        current.ShouldNotBeNull().Part.ShouldBeNull();
    }

    /// <summary>A part that is longer than two pieces, over two tries.</summary>
    [Fact]
    public async Task RunAsync_PartOfManyPieces_ComesWhole()
    {
        const int Length = 200_000;
        const int Long = 150_000;
        const int First = 100_000;
        byte[] file = [.. Enumerable.Range(0, Length).Select(place => (byte)(place % 251))];
        int sent = 0;
        using Stands network = new(request =>
        {
            (int first, int last) = RangeOf(request.Headers.GetValues("x-ms-range").Single());
#pragma warning disable CA2000 // Whoever gets the answer disposes of it.
            HttpResponseMessage answer = new(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(file[first..(sent++ == 0 ? first + First : last + 1)]),
            };
#pragma warning restore CA2000
            answer.Headers.ETag = new EntityTagHeaderValue($"\"{Tag}\"");
            answer.Content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, Length);
            return answer;
        });
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        byte[] into = new byte[Long];

        PartResult result = await PartRequest
            .RunAsync(
                container,
                PartOf(From, Long) with
                {
                    FileLength = Length,
                },
                into,
                new Tries(2),
                new StorageMemory(),
                limit: null,
                TimeProvider.System,
                Cancel
            )
            .WaitAsync(s_longEnough, Cancel);

        (result.Request.HasAnswer(out _), result.BytesFromTheStart).ShouldBe((true, Long));
        network.Ranges.ShouldBe(["bytes=5-150004", "bytes=100005-150004"]);
        into.AsSpan().SequenceEqual(file.AsSpan(From, Long)).ShouldBeTrue();
    }

    /// <summary>Stands in for the network where a test needs a body that no server can send.</summary>
    private sealed class Stands(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Ranges { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Ranges.Enqueue(request.Headers.GetValues("x-ms-range").Single());
            request.Headers.IfMatch.ToString().ShouldBe($"\"{Tag}\"");
            return Task.FromResult(answer(request));
        }
    }

    /// <summary>The right headers for a request, and this body.</summary>
    private static HttpResponseMessage RightWith(HttpRequestMessage request, Func<byte[], HttpContent> body)
    {
        (int first, int last) = RangeOf(request.Headers.GetValues("x-ms-range").Single());
#pragma warning disable CA2000 // Whoever gets the answer disposes of it.
        HttpResponseMessage answer = new(HttpStatusCode.PartialContent) { Content = body(s_file[first..(last + 1)]) };
#pragma warning restore CA2000
        answer.Headers.ETag = new EntityTagHeaderValue($"\"{Tag}\"");
        answer.Content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, FileLength);
        return answer;
    }

    /// <summary>
    /// A body that gives some bytes, and then nothing until the test says so, not even when it is cancelled or closed. After that, what it gives is wrong.
    /// </summary>
    private sealed class Hangs(byte[] bytes, int gives) : Stream
    {
        private readonly TaskCompletionSource _goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _isOver = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _place;

        /// <summary>Lets the read that hangs come to its end.</summary>
        public async Task GoOnAsync()
        {
            _goesOn.SetResult();
            await _isOver.Task.WaitAsync(s_longEnough, Cancel);
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (_place < gives)
            {
                int count = Math.Min(buffer.Length, gives - _place);
                bytes.AsMemory(_place, count).CopyTo(buffer);
                _place += count;
                return count;
            }
#pragma warning disable VSTHRD003 // The test ends it.
            await _goesOn.Task;
#pragma warning restore VSTHRD003
            buffer.Span.Fill(0xEE);
            _isOver.SetResult();
            return buffer.Length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Keeps the tries, so that a test can wait for one that the request has given up.</summary>
    private sealed class Keeps(StorageWork<int> inner) : IRequestWork<StorageAnswer<int>>
    {
        private readonly List<Task> _tries = [];

        public bool HasToken => inner.HasToken;

        public RequestEnd? NotPrepared => inner.NotPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            inner.PrepareAfterWaitAsync(left, stop);

        public Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop)
        {
            Task<TryAnswer<StorageAnswer<int>>> one = inner.SendAsync(report, stop);
            _tries.Add(one);
            return one;
        }

        public void TryIsOver(bool counts) => inner.TryIsOver(counts);

        /// <summary>All are over, and have done whatever they do with what came late.</summary>
        public Task AreOverAsync() => Task.WhenAll(_tries).WaitAsync(s_longEnough, Cancel);
    }

    /// <summary>How the test ends a wait.</summary>
    public enum Ends
    {
        Limit,
        Cancellation,
        Piece,
    }

    /// <summary>
    /// Two tries were given up and still read, so both pieces of memory are in use. The third try waits for one, and nothing is sent meanwhile. The wait ends
    /// like any other, and what the late reads bring gets nowhere.
    /// </summary>
    [Theory]
    [InlineData(Ends.Limit)]
    [InlineData(Ends.Cancellation)]
    [InlineData(Ends.Piece)]
    public async Task RunAsync_BothPiecesAreStillReadInto_WaitsForOne(Ends ends)
    {
        List<Hangs> bodies = [];
        using Stands network = new(request => RightWith(request, bytes =>
            {
                if (bodies.Count == 2)
                {
                    return new ByteArrayContent(bytes);
                }
                bodies.Add(new Hangs(bytes, gives: 3));
                return new StreamContent(bodies[^1]);
            }));
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        byte[] into = new byte[Count];
        TimeSpan? limit = ends is Ends.Limit ? 3 * RequestWait.LongestSilence : null;
        Keeps? kept = null;
        Task<PartResult> run = RunAsync(
            container,
            into,
            new Tries(5),
            clock,
            limit,
            around: work => kept = new Keeps(work),
            program: program.Token
        );
        for (int silences = 0; silences < 2; silences++)
        {
            (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
            clock.Now += RequestWait.LongestSilence;
            clock.Fire().ShouldBeTrue();
        }
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        network.Ranges.ShouldBe(["bytes=5-14", "bytes=8-14"]);

        if (ends is Ends.Limit)
        {
            clock.Now += RequestWait.LongestSilence;
            clock.Fire().ShouldBeTrue();
        }
        else if (ends is Ends.Cancellation)
        {
            await program.CancelAsync();
        }
        else
        {
            await bodies[0].GoOnAsync();
        }

        PartResult result = await run;
        await Task.WhenAll(bodies.Skip(ends is Ends.Piece ? 1 : 0).Select(body => body.GoOnAsync()));
        await kept.ShouldNotBeNull().AreOverAsync();
        if (ends is Ends.Piece)
        {
            (result.Request.HasAnswer(out _), result.BytesFromTheStart).ShouldBe((true, Count));
            network.Ranges.ShouldBe(["bytes=5-14", "bytes=8-14", "bytes=11-14"]);
            into.ShouldBe(s_file[From..(From + Count)]);
        }
        else
        {
            result.Request.End.Reason.ShouldBe(
                ends is Ends.Limit ? RequestEndReason.TimeIsUp : RequestEndReason.Cancelled
            );
            (result.BytesFromTheStart, network.Ranges.Count).ShouldBe((6, 2));
            into.ShouldBe([.. s_file[From..(From + 6)], 0, 0, 0, 0]);
        }
    }

    /// <summary>The request has given up its only try, and gives the memory back. The read ends after that, and its bytes go nowhere.</summary>
    [Theory]
    [InlineData(Ends.Limit)]
    [InlineData(Ends.Cancellation)]
    public async Task RunAsync_ReadEndsAfterTheRequest_WritesNothing(Ends ends)
    {
        List<Hangs> bodies = [];
        using Stands network = new(request => RightWith(request, bytes =>
            {
                bodies.Add(new Hangs(bytes, gives: 3));
                return new StreamContent(bodies[^1]);
            }));
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        byte[] into = new byte[Count];
        TimeSpan? limit = ends is Ends.Limit ? TimeSpan.FromSeconds(10) : null;
        Keeps? kept = null;
        Task<PartResult> run = RunAsync(
            container,
            into,
            new Tries(5),
            clock,
            limit,
            around: work => kept = new Keeps(work),
            program: program.Token
        );
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        if (ends is Ends.Limit)
        {
            clock.Now += TimeSpan.FromSeconds(10);
            clock.Fire().ShouldBeTrue();
        }
        else
        {
            await program.CancelAsync();
        }
        PartResult result = await run;

        await bodies.ShouldHaveSingleItem().GoOnAsync();
        await kept.ShouldNotBeNull().AreOverAsync();

        result.BytesFromTheStart.ShouldBe(3);
        into.ShouldBe([6, 7, 8, 0, 0, 0, 0, 0, 0, 0]);
    }

    /// <summary>Sends the request, and then fails in a way that no rule foresees, while the answer is still coming.</summary>
    private sealed class Fails(StorageWork<int> inner) : IRequestWork<StorageAnswer<int>>
    {
        /// <summary>The try that nobody waits for.</summary>
        public Task? Goes { get; private set; }

        public bool HasToken => inner.HasToken;

        public RequestEnd? NotPrepared => inner.NotPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            inner.PrepareAfterWaitAsync(left, stop);

        public Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop)
        {
            Goes = inner.SendAsync(report, stop);
            throw new TimeZoneNotFoundException();
        }

        public void TryIsOver(bool counts) => inner.TryIsOver(counts);
    }

    /// <summary>The request fails before it has decided about its try. The caller has its memory back all the same, and nothing writes there any more.</summary>
    [Fact]
    public async Task RunAsync_FailsUnforeseenDuringATry_TheReadWritesNothingAfterwards()
    {
        List<Hangs> bodies = [];
        using Stands network = new(request => RightWith(request, bytes =>
            {
                bodies.Add(new Hangs(bytes, gives: 3));
                return new StreamContent(bodies[^1]);
            }));
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        byte[] into = new byte[Count];

        Fails? inside = null;
        await Should.ThrowAsync<TimeZoneNotFoundException>(() =>
            RunAsync(container, into, new Tries(1), around: work => inside = new Fails(work))
        );
        await bodies.ShouldHaveSingleItem().GoOnAsync();
#pragma warning disable VSTHRD003 // The test has let it go on.
        await inside.ShouldNotBeNull().Goes.ShouldNotBeNull().WaitAsync(s_longEnough, Cancel);
#pragma warning restore VSTHRD003

        into.ShouldBe([6, 7, 8, 0, 0, 0, 0, 0, 0, 0]);
    }

    /// <summary>A layer around the request makes one fault, and the next try asks for just what is missing by then.</summary>
    [Theory]
    [InlineData(RequestFault.Delay, nameof(RetryFailure.NoAnswer), new[] { "bytes=5-14" })]
    [InlineData(RequestFault.Refuse, nameof(RetryFailure.NoConnection), new[] { "bytes=5-14" })]
    [InlineData(RequestFault.CutOff, nameof(RetryFailure.BrokenOff), new[] { "bytes=5-14", "bytes=8-14" })]
    [InlineData(RequestFault.LoseReply, nameof(RetryFailure.NoAnswer), new[] { "bytes=5-14", "bytes=5-14" })]
    public async Task RunAsync_FaultInTheFirstTry_TheNextAsksForWhatIsMissing(
        RequestFault fault,
        string failure,
        string[] ranges
    )
    {
        using Stands network = new(request => RightWith(request, bytes => new ByteArrayContent(bytes)));
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        using RequestClock clock = new();
        byte[] into = new byte[Count];
        RequestFaultLayer<int>? layer = null;
        Task<PartResult> run = RunAsync(container, into, new Tries(2), clock, around: work =>
            layer = new RequestFaultLayer<int>(work, fault) { CutsAfter = 3 }
        );
        if (fault is RequestFault.Delay or RequestFault.LoseReply)
        {
            (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
            await layer.ShouldNotBeNull().Holds.WaitAsync(s_longEnough, Cancel);
            clock.Now += RequestWait.LongestSilence;
            clock.Fire().ShouldBeTrue();
        }

        PartResult result = await run;

        (result.Request.HasAnswer(out _), result.BytesFromTheStart).ShouldBe((true, Count));
        (result.Request.End.LastFailure?.ToString()).ShouldBe(failure);
        network.Ranges.ShouldBe(ranges);
        into.ShouldBe(s_file[From..(From + Count)]);
    }

    /// <summary>
    /// Holds the first try back, whatever it is told, and lets it through only when the second one has begun. The second goes on after that.
    /// </summary>
    private sealed class LetsTheFirstThroughLate(StorageWork<int> inner) : IRequestWork<StorageAnswer<int>>
    {
        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<TryAnswer<StorageAnswer<int>>>? _first;

        public bool HasToken => inner.HasToken;

        public RequestEnd? NotPrepared => inner.NotPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            inner.PrepareAfterWaitAsync(left, stop);

        public Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop) =>
            _first is null ? _first = HoldAsync(report, stop) : AfterTheFirstAsync(_first, report, stop);

        public void TryIsOver(bool counts) => inner.TryIsOver(counts);

#pragma warning disable VSTHRD003 // This class has begun both.
        private async Task<TryAnswer<StorageAnswer<int>>> HoldAsync(ITryReport report, CancellationToken stop)
        {
            await _second.Task;
            return await inner.SendAsync(report, stop);
        }

        private async Task<TryAnswer<StorageAnswer<int>>> AfterTheFirstAsync(
            Task<TryAnswer<StorageAnswer<int>>> first,
            ITryReport report,
            CancellationToken stop
        )
        {
            _second.SetResult();
            await first.WaitAsync(s_longEnough, Cancel);
            return await inner.SendAsync(report, stop);
        }
#pragma warning restore VSTHRD003
    }

    /// <summary>The try that is under way by then is another one. If the late request took it, two would write to one place.</summary>
    [Fact]
    public async Task RunAsync_RequestIsLetThroughAfterItsTry_SendsNothing()
    {
        using Stands network = new(request => RightWith(request, bytes => new ByteArrayContent(bytes)));
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        using RequestClock clock = new();
        byte[] into = new byte[Count];
        Task<PartResult> run = RunAsync(
            container,
            into,
            new Tries(2),
            clock,
            around: work => new LetsTheFirstThroughLate(work)
        );
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        clock.Now += RequestWait.LongestSilence;
        clock.Fire().ShouldBeTrue();

        PartResult result = await run;

        (result.Request.HasAnswer(out _), result.Request.End.Tries, result.BytesFromTheStart).ShouldBe(
            (true, 2, Count)
        );
        network.Ranges.ShouldBe(["bytes=5-14"]);
        into.ShouldBe(s_file[From..(From + Count)]);
    }

    /// <summary>The answer really breaks off, and a loss was planned for the same try. The bytes that came before that are there.</summary>
    [Theory]
    [InlineData(RequestFault.CutOff)]
    [InlineData(RequestFault.LoseReply)]
    public async Task RunAsync_BreaksOffWhileAFaultWasPlanned_TheNextAsksForTheRest(RequestFault fault)
    {
        Came came = await AskAsync(
            (request, number) => number == 1 ? BreaksOffAfter(request, 4) : Good(request),
            around: work => new RequestFaultLayer<int>(work, fault)
        );

        ShouldBeWhole(came);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=9-14"]);
    }

    /// <summary>The file has changed, and a loss was planned for the same try. What storage has said goes first.</summary>
    [Theory]
    [InlineData(RequestFault.CutOff)]
    [InlineData(RequestFault.LoseReply)]
    public async Task RunAsync_WrongAnswerWhileAFaultWasPlanned_TheAnswerGoesFirst(RequestFault fault)
    {
        Came came = await AskAsync(
            (request, _) => Good(request, "0x8E"),
            around: work => new RequestFaultLayer<int>(work, fault)
        );

        (came.Fault, came.Requests.Count).ShouldBe((AnswerFault.Changed, 1));
    }

    /// <summary>Passes on how a try went, and says nothing of its bytes.</summary>
    private sealed class SaysNothing(StorageWork<int> inner) : IRequestWork<StorageAnswer<int>>, ITryReport
    {
        private int _sent;

        /// <summary>Whether each try counted.</summary>
        public List<bool> Over { get; } = [];

        public bool HasToken => inner.HasToken;

        public RequestEnd? NotPrepared => inner.NotPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            inner.PrepareAfterWaitAsync(left, stop);

        public Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop) =>
            inner.SendAsync(++_sent == 1 ? this : report, stop);

        public void TryIsOver(bool counts)
        {
            Over.Add(counts);
            inner.TryIsOver(counts);
        }

        public void BeginAnew() { }

        public void StandStill() { }

        public void Holds(int bytes) { }
    }

    /// <summary>A good outcome, but nobody has told how many bytes are there. Those two contradict each other, so all is asked for again.</summary>
    [Fact]
    public async Task RunAsync_GoodOutcomeWithoutItsReports_CountsAsBrokenOff()
    {
        SaysNothing? inside = null;
        Came came = await AskAsync((request, _) => Good(request), around: work => inside = new SaysNothing(work));

        ShouldBeWhole(came);
        came.Ranges.ShouldBe(["bytes=5-14", "bytes=5-14"]);
        came.Result.Request.End.LastFailure.ShouldBe(RetryFailure.BrokenOff);
        inside.ShouldNotBeNull().Over.ShouldBe([true, true]);
    }

    /// <summary>Notes how it is prepared. Its tries fail at first, and then end when the test says so.</summary>
    private sealed class Notes(int failures) : IRequestWork<StorageAnswer<int>>
    {
        public List<string> Prepared { get; } = [];

        public ITryReport? Request { get; private set; }

        private int _sent;

        public bool HasToken { get; init; } = true;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => NoteAsync("before", left);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            NoteAsync("after a wait", left);

        public Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop)
        {
            Request = report;
            return ++_sent <= failures
                ? Task.FromResult(new TryAnswer<StorageAnswer<int>>(new TryOutcome(RetryFailure.Busy)))
                : new TaskCompletionSource<TryAnswer<StorageAnswer<int>>>().Task;
        }

        public void TryIsOver(bool counts) { }

        private Task<bool> NoteAsync(string when, TimeSpan? left)
        {
            Prepared.Add(string.Create(CultureInfo.InvariantCulture, $"{when}, {left?.TotalSeconds} left"));
            return Task.FromResult(true);
        }
    }

    /// <summary>Grants a second before each further try.</summary>
    private sealed class ASecond : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) =>
            next.FailedTries == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(1);
    }

    /// <summary>After a wait, a token is looked for only if there is none, and by the rule for that moment.</summary>
    [Theory]
    [InlineData(true, new[] { "before, 100 left", "before, 100 left" })]
    [InlineData(
        false,
        new[] { "before, 100 left", "after a wait, 100 left", "before, 100 left", "after a wait, 99 left" }
    )]
    public async Task RunAsync_FurtherTryAfterAWait_PreparesWhatStandsInside(bool hasToken, string[] prepared)
    {
        using Stands network = new(_ => throw new HttpRequestException());
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        Notes inside = new(failures: 1) { HasToken = hasToken };
        Task<PartResult> run = RunAsync(
            container,
            new byte[Count],
            new ASecond(),
            clock,
            TimeSpan.FromSeconds(100),
            around: _ => inside,
            program: program.Token
        );
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        clock.Now += TimeSpan.FromSeconds(1);
        clock.Fire().ShouldBeTrue();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();

        await program.CancelAsync();

        (await run).Request.End.Tries.ShouldBe(2);
        inside.Prepared.ShouldBe(prepared);
    }

    /// <summary>What a try tells of its time gets to the request: bytes begin the silence anew, and a sign-in lets it stand still.</summary>
    [Fact]
    public async Task RunAsync_TryTellsOfItsTime_TheRequestHearsIt()
    {
        using Stands network = new(_ => throw new HttpRequestException());
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        Notes inside = new(failures: 0);
        Task<PartResult> run = RunAsync(
            container,
            new byte[Count],
            new Tries(1),
            clock,
            around: _ => inside,
            program: program.Token
        );
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        clock.Due.ShouldBe(RequestWait.LongestSilence);
        clock.Now = TimeSpan.FromSeconds(20);
        ITryReport request = inside.Request.ShouldNotBeNull();

        request.BeginAnew();
        TimeSpan? afterBytes = clock.Due;
        request.StandStill();
        TimeSpan? inASignIn = clock.Due;

        (afterBytes, inASignIn).ShouldBe((TimeSpan.FromSeconds(50), null));
        await program.CancelAsync();
        (await run).Request.End.Reason.ShouldBe(RequestEndReason.Cancelled);
    }

    /// <summary>The wait for a piece of memory counts to the limit. So less is left for the token behind it.</summary>
    [Fact]
    public async Task RunAsync_WaitsForAPiece_LessTimeIsLeftForTheToken()
    {
        List<Hangs> bodies = [];
        List<double?> left = [];
        using Stands network = new(request => RightWith(request, bytes =>
            {
                if (bodies.Count == 2)
                {
                    return new ByteArrayContent(bytes);
                }
                bodies.Add(new Hangs(bytes, gives: 3));
                return new StreamContent(bodies[^1]);
            }));
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        using RequestClock clock = new();
        Task<PartResult> run = RunAsync(
            container,
            new byte[Count],
            new Tries(5),
            clock,
            TimeSpan.FromSeconds(100),
            around: work => new Watches(work, left)
        );
        for (int silences = 0; silences < 2; silences++)
        {
            (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
            clock.Now += RequestWait.LongestSilence;
            clock.Fire().ShouldBeTrue();
        }
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        clock.Now += TimeSpan.FromSeconds(7);

        await bodies[0].GoOnAsync();

        (await run).BytesFromTheStart.ShouldBe(Count);
        await bodies[1].GoOnAsync();
        left.ShouldBe([100, 70, 33]);
    }

    /// <summary>Notes how much time is left when it is prepared.</summary>
    private sealed class Watches(StorageWork<int> inner, List<double?> seen) : IRequestWork<StorageAnswer<int>>
    {
        public bool HasToken => inner.HasToken;

        public RequestEnd? NotPrepared => inner.NotPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop)
        {
            seen.Add(left?.TotalSeconds);
            return inner.PrepareAsync(left, stop);
        }

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            inner.PrepareAfterWaitAsync(left, stop);

        public Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop) =>
            inner.SendAsync(report, stop);

        public void TryIsOver(bool counts) => inner.TryIsOver(counts);
    }

    /// <summary>Which ranges the tries have to ask for, one after the other.</summary>
    /// <param name="from">Where the part begins.</param>
    /// <param name="count">How long it is.</param>
    /// <param name="cuts">For each try, after how many bytes the answer ends, and whether it does: 0 for the answer itself, 1 for the layer.</param>
    /// <param name="most">So many bytes the layer lets through.</param>
    private static List<(int First, int Last)> Expected(int from, int count, (int After, int Kind)[] cuts, int most)
    {
        List<(int First, int Last)> ranges = [];
        int first = from;
        int last = from + count - 1;
        for (int number = 0; ; number++)
        {
            ranges.Add((first, last));
            int missing = last - first + 1;
            int kind = number < cuts.Length ? cuts[number].Kind : 2;
            if (kind > 1 || (kind == 0 && cuts[number].After >= missing))
            {
                return ranges;
            }
            // The last byte counts only with the end of the answer.
            first += Math.Min(kind == 0 ? cuts[number].After : most, missing - 1);
        }
    }

    /// <summary>
    /// Any parts, answers that break off anywhere and cuts by the layer: the bytes are right in the end, and each try asks for just what the one before it has left.
    /// </summary>
    [Fact]
    public async Task RunAsync_AnyCuts_BringTheRightBytes()
    {
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        await Gen.Select(
                Gen.Int[0, FileLength - 1],
                Gen.Int[1, FileLength],
                Gen.Select(Gen.Int[0, 12], Gen.Int[0, 3]).Array[0, 6]
            )
            .SampleAsync(
                async (from, wanted, cuts) =>
                {
                    int count = Math.Min(wanted, FileLength - from);
                    int sent = 0;
                    using Stands network = new(request => RightWith(request, bytes =>
                        {
                            int number = sent++;
                            return number < cuts.Length && cuts[number].Item2 == 0
                                ? new ByteArrayContent(bytes[..Math.Min(cuts[number].Item1, bytes.Length)])
                                : new ByteArrayContent(bytes);
                        }));
                    using HttpClient connection = StorageConnection.CreateClient(network);
                    StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);
                    byte[] into = new byte[count];
                    int most = cuts.Length == 0 ? 0 : cuts.Max(cut => cut.Item1);

                    PartResult result = await RunAsync(
                        container,
                        into,
                        new Tries(100),
                        from: from,
                        around: work => new RequestFaultLayer<int>(work, (_, _, number) =>
                            number <= cuts.Length && cuts[number - 1].Item2 == 1
                                ? RequestFault.CutOff
                                : RequestFault.None
                        )
                        {
                            CutsAfter = most,
                        }
                    );

                    (result.Request.HasAnswer(out _), result.BytesFromTheStart).ShouldBe((true, count));
                    into.ShouldBe(s_file[from..(from + count)]);
                    network.Ranges.Select(RangeOf).ShouldBe(Expected(from, count, cuts, most));
                },
                iter: 300
            );
    }
}
