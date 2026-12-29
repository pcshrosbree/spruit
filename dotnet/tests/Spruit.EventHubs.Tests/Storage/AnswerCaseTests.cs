using System.Globalization;
using System.Text;
using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// The cases in <c>testdata/answers/</c>, which both languages share: what Spruit reads out of an answer. Each goes over a real connection,
/// since the client below decides what a header that comes twice looks like.
/// </summary>
public sealed class AnswerCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more, and each is read.</summary>
    private const int WaitsAtLeast = 48;
    private const int CodesAtLeast = 26;
    private const int IdsAtLeast = 18;
    private const int PagesAtLeast = 102;
    private const int PartsAtLeast = 77;
    private const int FoldersAtLeast = 24;
    private const int LengthsAtLeast = 20;
    private const int PageLengthsAtLeast = 8;

    private static readonly Uri s_address = new("https://account.example/files");

    /// <summary>Of real time. A request that does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static readonly List<JsonElement> s_waits = CasesIn("waits.json");
    private static readonly List<JsonElement> s_codes = CasesIn("codes.json");
    private static readonly List<JsonElement> s_ids = CasesIn("ids.json");
    private static readonly List<JsonElement> s_pages = CasesIn("pages.json");
    private static readonly List<JsonElement> s_parts = CasesIn("parts.json");
    private static readonly List<JsonElement> s_folders = CasesIn("folders.json");
    private static readonly List<JsonElement> s_lengths = CasesIn("lengths.json");
    private static readonly List<JsonElement> s_pageLengths = CasesIn("page-lengths.json");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static TheoryData<string> Waits() => [.. s_waits.Select(one => TextOf(one, "name"))];

    public static TheoryData<string> Codes() => [.. s_codes.Select(one => TextOf(one, "name"))];

    public static TheoryData<string> Ids() => [.. s_ids.Select(one => TextOf(one, "name"))];

    public static TheoryData<string> Pages() => [.. s_pages.Select(one => TextOf(one, "name"))];

    public static TheoryData<string> Parts() => [.. s_parts.Select(one => TextOf(one, "name"))];

    public static TheoryData<string> Folders() => [.. s_folders.Select(one => TextOf(one, "name"))];

    public static TheoryData<string> Lengths() => [.. s_lengths.Select(one => TextOf(one, "name"))];

    public static TheoryData<string> PageLengths() => [.. s_pageLengths.Select(one => TextOf(one, "name"))];

    /// <summary>A clock that stands still.</summary>
    private sealed class StillClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static List<JsonElement> CasesIn(string file)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "testdata", "answers", file);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone().Deserialize<List<JsonElement>>() ?? throw new InvalidDataException(file);
    }

    private static string TextOf(JsonElement one, string key) =>
        one.GetProperty(key).GetString() ?? throw new InvalidDataException(key);

    private static JsonElement CaseOf(List<JsonElement> cases, string name) =>
        cases.Single(one => string.Equals(TextOf(one, "name"), name, StringComparison.Ordinal));

    /// <summary>The headers of a case, as they stand in an answer.</summary>
    private static string HeadersOf(JsonElement one)
    {
        List<List<string>> pairs = one.GetProperty("headers").Deserialize<List<List<string>>>().ShouldNotBeNull();
        return string.Concat(pairs.Select(pair => $"{pair[0]}: {pair[1]}\r\n"));
    }

    /// <summary>Asks for a page, and gets this answer.</summary>
    private static async Task<TryAnswer<StorageAnswer<ListingPage>>> AskAsync(ServerAnswer answer, TimeProvider clock)
    {
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection, clock);
        return await container.ListAsync("", null, null, new SilenceCount(), Cancel).WaitAsync(s_longEnough, Cancel);
    }

    [Fact]
    public void Cases_AreAllThere()
    {
        s_waits.Count.ShouldBeGreaterThanOrEqualTo(WaitsAtLeast);
        s_codes.Count.ShouldBeGreaterThanOrEqualTo(CodesAtLeast);
        s_ids.Count.ShouldBeGreaterThanOrEqualTo(IdsAtLeast);
        s_pages.Count.ShouldBeGreaterThanOrEqualTo(PagesAtLeast);
        s_parts.Count.ShouldBeGreaterThanOrEqualTo(PartsAtLeast);
        s_folders.Count.ShouldBeGreaterThanOrEqualTo(FoldersAtLeast);
        s_lengths.Count.ShouldBeGreaterThanOrEqualTo(LengthsAtLeast);
        s_pageLengths.Count.ShouldBeGreaterThanOrEqualTo(PageLengthsAtLeast);
    }

    [Theory]
    [MemberData(nameof(Waits))]
    public async Task ListAsync_ACaseOfAWait_ReadsTheWait(string name)
    {
        JsonElement one = CaseOf(s_waits, name);
        ServerAnswer asked = ServerAnswer.Of(one.GetProperty("status").GetInt32(), headers: HeadersOf(one));
        DateTimeOffset now = DateTimeOffset.Parse(TextOf(one, "now"), CultureInfo.InvariantCulture);
        long? expected = one.GetProperty("wait").Deserialize<long?>();

        TimeSpan? wait = (await AskAsync(asked, new StillClock(now))).Outcome.RequestedWait;

        (wait?.Ticks).ShouldBe(expected * TimeSpan.TicksPerMillisecond);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public async Task ListAsync_ACaseOfACode_KeepsTheCodeIfSpruitKnowsIt(string name)
    {
        JsonElement one = CaseOf(s_codes, name);
        string? header = one.GetProperty("header").GetString();
        int status = one.GetProperty("status").GetInt32();

        TryAnswer<StorageAnswer<ListingPage>> answer = await AskAsync(
            ServerAnswer.Of(status, headers: header is null ? "" : $"x-ms-error-code: {header}\r\n"),
            TimeProvider.System
        );

        AnswerHead head = answer.Answer.Head.ShouldNotBeNull();
        (head.Error?.ToString()).ShouldBe(one.GetProperty("code").GetString());
        head.Status.ShouldBe(status);
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task ListAsync_ACaseOfAnId_KeepsItInOneFormAlone(string name)
    {
        JsonElement one = CaseOf(s_ids, name);

        TryAnswer<StorageAnswer<ListingPage>> answer = await AskAsync(
            ServerAnswer.Of(404, headers: HeadersOf(one)),
            TimeProvider.System
        );

        AnswerHead head = answer.Answer.Head.ShouldNotBeNull();
        (head.RequestId?.ToString()).ShouldBe(one.GetProperty("id").GetString());
        head.Status.ShouldBe(404);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task ListAsync_ACaseOfAPage_ReadsItOrSaysThatItIsNone(string name)
    {
        JsonElement one = CaseOf(s_pages, name);
        int status = one.TryGetProperty("status", out JsonElement other) ? other.GetInt32() : 200;

        TryAnswer<StorageAnswer<ListingPage>> listing = await AskAsync(
            ServerAnswer.Of(status, TextOf(one, "page")),
            TimeProvider.System
        );

        // An unreadable page is not asked for again either.
        listing.Outcome.ShouldBe(new TryOutcome(null));
        StorageAnswer<ListingPage> answer = listing.Answer;

        List<JsonElement>? files = one.GetProperty("files").Deserialize<List<JsonElement>?>();
        if (files is null)
        {
            (answer.Value(), answer.Fault).ShouldBe((null, AnswerFault.NoListing));
            return;
        }
        answer.Fault.ShouldBeNull();
        ListingPage page = answer.Value().ShouldNotBeNull();
        page.Next.ShouldBe(one.GetProperty("next").GetString());
        page.Blobs.ShouldBe(
            files.Select(file => new ListedBlob(
                TextOf(file, "name"),
                file.GetProperty("length").Deserialize<long?>(),
                file.GetProperty("etag").GetString(),
                file.GetProperty("archived").GetBoolean()
            ))
        );
    }

    [Theory]
    [MemberData(nameof(PageLengths))]
    public async Task ListAsync_ACaseOfAPagesLength_TakesThePageOrSaysThatItBrokeOff(string name)
    {
        JsonElement one = CaseOf(s_pageLengths, name);

        TryAnswer<StorageAnswer<ListingPage>> said = await AskAsync(
            new ServerAnswer(
                one.GetProperty("status").GetInt32(),
                [Encoding.UTF8.GetBytes(TextOf(one, "page"))],
                HeadersOf(one),
                GivesLength: false
            ),
            TimeProvider.System
        );

        bool isPage = said.Outcome == new TryOutcome(null) && said.Answer.Value() is not null;
        // Nobody has seen the status, so nobody hears of it.
        bool isBrokenOff = said.Outcome == new TryOutcome(RetryFailure.BrokenOff) && said.Answer.Head is null;
        (
            isPage ? "page"
            : isBrokenOff ? "broken-off"
            : $"{said}"
        ).ShouldBe(TextOf(one, "result"));
    }

    /// <summary>Storage was busy, but nobody has seen that. So the strategy does not hear of it, nor of the wait.</summary>
    [Fact]
    public async Task ListAsync_ABusyAnswerWithAnInvalidLength_TellsOfNoStatusAndNoWait()
    {
        TryAnswer<StorageAnswer<ListingPage>> sound = await AskAsync(
            ServerAnswer.Of(503, headers: "Retry-After: 30\r\n"),
            TimeProvider.System
        );
        TryAnswer<StorageAnswer<ListingPage>> invalid = await AskAsync(
            new ServerAnswer(503, [], "Retry-After: 30\r\nContent-Length: ten\r\n", GivesLength: false),
            TimeProvider.System
        );

        sound.Outcome.ShouldBe(new TryOutcome(RetryFailure.Busy, 503, TimeSpan.FromSeconds(30)));
        invalid.Outcome.ShouldBe(new TryOutcome(RetryFailure.BrokenOff));
        invalid.Answer.Head.ShouldBeNull();
    }

    /// <summary>This status never has a body, and the length counts all the same.</summary>
    [Fact]
    public async Task ListAsync_AnAnswerWithoutABodyWithAnInvalidLength_BrokeOff()
    {
        TryAnswer<StorageAnswer<ListingPage>> said = await AskAsync(
            new ServerAnswer(204, [], "Content-Length: ten\r\n", GivesLength: false),
            TimeProvider.System
        );

        said.Outcome.ShouldBe(new TryOutcome(RetryFailure.BrokenOff));
        said.Answer.Head.ShouldBeNull();
    }

    /// <summary>Allows one try.</summary>
    private sealed class OneTry : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries == 0 ? TimeSpan.Zero : null;
    }

    /// <summary>What the answer means, in the words of the cases.</summary>
    private static string MeaningOf(RequestResult<StorageAnswer<int>> result) =>
        result.HasAnswer(out StorageAnswer<int> answer)
            ? answer.Fault is { } fault
                ? MeaningOf(fault)
                : "part"
            : MeaningOf(result.End.LastFailure);

    private static string MeaningOf(AnswerFault fault) =>
        fault switch
        {
            AnswerFault.Changed => "file-changed",
            AnswerFault.Gone => "file-gone",
            AnswerFault.InArchiveTier => "file-in-archive-tier",
            AnswerFault.NotWhatWasAsked => "not-what-was-asked-for",
            AnswerFault.Refused => "refused",
            _ => fault.ToString(),
        };

    private static string MeaningOf(RetryFailure? failure) =>
        failure switch
        {
            RetryFailure.BrokenOff => "broken-off",
            RetryFailure.Busy or RetryFailure.ServerError => "tried-again",
            _ => $"{failure}",
        };

    /// <summary>The question goes out as Spruit sends it, for the properties and not for bytes.</summary>
    [Theory]
    [MemberData(nameof(Folders))]
    public async Task PropertiesAsync_ACaseOfAnEntry_SaysWhatItIs(string name)
    {
        JsonElement one = CaseOf(s_folders, name);
        await using StorageServer server = new(_ =>
        // The server adds no header of its own: a case can have the length too.
        new ServerAnswer(one.GetProperty("status").GetInt32(), [], HeadersOf(one), GivesLength: false));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        TryAnswer<StorageAnswer<EntryProperties>> said = await container
            .PropertiesAsync(container.AddressOf("a.avro").ShouldNotBeNull(), new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        string meaning =
            said.Outcome.Failure is { } failure ? MeaningOf(failure)
            : said.Answer.Fault is { } fault ? MeaningOf(fault)
            : said.Answer.HasValue(out EntryProperties found) && found.IsFolder ? "folder"
            : "file";
        meaning.ShouldBe(TextOf(one, "result"));
        ServerRequest request = server.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("HEAD");
        request.Headers.Keys.ShouldNotContain(key => key.Equals("x-ms-range", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The answer goes over a real connection. What follows from it is decided without a further request.</summary>
    [Theory]
    [MemberData(nameof(Lengths))]
    public async Task Of_ACaseOfAFileWithoutAListedByte_SaysWhatFollows(string name)
    {
        JsonElement one = CaseOf(s_lengths, name);
        JsonElement listed = one.GetProperty("listed");
        await using StorageServer server = new(_ => new ServerAnswer(200, [], HeadersOf(one), GivesLength: false));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        EntryAddress address = container.AddressOf("a.avro").ShouldNotBeNull();
        TryAnswer<StorageAnswer<EntryProperties>> said = await container
            .PropertiesAsync(address, new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);
        said.Answer.HasValue(out EntryProperties properties).ShouldBeTrue();
        long? listedLength = listed.GetProperty("length").Deserialize<long?>();
        ListedBlob blob = new("a.avro", listedLength, TextOf(listed, "etag"), IsArchived: false);

        FileStart start = FileStart.Of(blob, address, properties);

        string result =
            start.Obstacle is { } obstacle
                ? FileStart.KindOf(obstacle) switch
                {
                    FileFailureKind.SomebodyHasToAct => "somebody-has-to-act",
                    FileFailureKind.Changed => "file-changed",
                    var other => $"{other}",
                }
            : start.File.ShouldNotBeNull().Length > 0 ? "read"
            : "damaged";
        result.ShouldBe(TextOf(one, "result"));
        // The first request for a part has to name the listed version, and not the one of the answer.
        (start.File?.ETag ?? TextOf(listed, "etag")).ShouldBe(TextOf(listed, "etag"));
        long? length = start.File is { Length: > 0 } file ? file.Length : null;
        length.ShouldBe(one.GetProperty("length").Deserialize<long?>());
    }

    [Theory]
    [MemberData(nameof(Parts))]
    public async Task RunAsync_ACaseOfAPart_SaysWhatItMeansAndHowManyBytesCount(string name)
    {
        JsonElement one = CaseOf(s_parts, name);
        JsonElement listed = one.GetProperty("listed");
        long[] asked =
        [
            .. TextOf(one, "asked")["bytes=".Length..]
                .Split('-')
                .Select(end => long.Parse(end, CultureInfo.InvariantCulture)),
        ];
        byte[] body = Convert.FromHexString(TextOf(one, "body"));
        await using StorageServer server = new(_ => new ServerAnswer(
            one.GetProperty("status").GetInt32(),
            [body],
            HeadersOf(one),
            GivesLength: false
        ));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        byte[] into = new byte[asked[1] - asked[0] + 1L];
        FilePart part = new(
            container.AddressOf("a.avro").ShouldNotBeNull(),
            TextOf(listed, "etag"),
            listed.GetProperty("length").GetInt64(),
            asked[0],
            into.Length
        );

        PartResult result = await PartRequest
            .RunAsync(
                container,
                part,
                into,
                new OneTry(),
                new StorageMemory(),
                limit: null,
                TimeProvider.System,
                Cancel
            )
            .WaitAsync(s_longEnough, Cancel);

        int counts = one.GetProperty("counts").GetInt32();
        (MeaningOf(result.Request), result.BytesFromTheStart).ShouldBe((TextOf(one, "result"), counts));
        into[..counts].ShouldBe(body[..counts]);
        server.Requests.ShouldHaveSingleItem().Headers["x-ms-range"].ShouldBe(TextOf(one, "asked"));
    }
}
