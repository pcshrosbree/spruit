using System.Collections.Concurrent;
using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Names;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What storage does with an entry of a <see cref="StoredPartition"/>.</summary>
public enum EntryState
{
    /// <summary>It is a file, as listed.</summary>
    Sound,

    /// <summary>It has another version by now.</summary>
    Changed,

    /// <summary>It is no longer there.</summary>
    Gone,

    /// <summary>The listing says that it is in the archive tier.</summary>
    Archived,

    /// <summary>It is a folder. The listing gives it no byte.</summary>
    Folder,

    /// <summary>The listing has an ETag that does not count.</summary>
    NoETag,

    /// <summary>It is a file, and the listing does not say how long it is.</summary>
    NoLength,

    /// <summary>Neither the listing nor the answer about its properties says how long it is.</summary>
    NoLengthAnywhere,

    /// <summary>The answer about its properties has no ETag.</summary>
    NoETagInTheAnswer,

    /// <summary>The program has no right to read it.</summary>
    Refused,
}

/// <summary>An entry of the container.</summary>
/// <param name="Name">Its whole name.</param>
/// <param name="Bytes">What it holds.</param>
/// <param name="State">What storage does with it.</param>
internal sealed record StoredEntry(string Name, byte[] Bytes, EntryState State = EntryState.Sound)
{
    /// <summary>The ETag that the listing has. Null for the one of every file.</summary>
    public string? Tag { get; init; }

    public bool IsNamed(string name) => string.Equals(Name, name, StringComparison.Ordinal);
}

/// <summary>How a partition is read from the server.</summary>
internal sealed record PartitionRead
{
    /// <summary>Gets the name of an entry and the request for it. What it gives takes the place of the server's own answer. Null for that one.</summary>
    public Func<string, ServerRequest, ServerAnswer?>? Answer { get; init; }

    /// <summary>Hears of the requests about files, and not of those for the listing. Null for one try each.</summary>
    public IRetryStrategy? Strategy { get; init; }

    public CaptureLimits Limits { get; init; } = CaptureLimits.Default;

    public CancellationToken? Stop { get; init; }

    public int Part { get; init; } = StorageFileReader.PartBytes;

    public Start Start { get; init; } = new Start.Earliest();

    /// <summary>Where the read stands, if it goes on with these files.</summary>
    public ReadPlace? Behind { get; init; }

    public bool AlsoUsesHub { get; init; }

    /// <summary>For each request about a file.</summary>
    public TimeSpan? Limit { get; init; }

    /// <summary>For the requests about files.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public Func<StorageWork<int>, IRequestWork<StorageAnswer<int>>>? Around { get; init; }

    public Func<
        StorageWork<EntryProperties>,
        IRequestWork<StorageAnswer<EntryProperties>>
    >? AroundQuestion { get; init; }

    /// <summary>How long a joined read waits at the end of the files. Null for <see cref="StoredPartition.Wait"/>.</summary>
    public WaitTimes? Wait { get; init; }

    /// <summary>How long a joined read waits for the hub. Null for <see cref="StoredPartition.AnswerTime"/>.</summary>
    public TimeSpan? AnswerTime { get; init; }

    /// <summary>For the hub, in a joined read. One try if there is none.</summary>
    public IRetryStrategy? HubStrategy { get; init; }

    /// <summary>Says how far the hub's partition goes, in a joined read. Null for a hub that has never removed anything.</summary>
    public IHubQuestion? HubQuestion { get; init; }

    /// <summary>So long the hub is tried.</summary>
    public TimeSpan? HubTimeout { get; init; }

    /// <summary>Sees the list before the reader has it.</summary>
    public Action<PartitionListing>? Listed { get; init; }
}

/// <summary>Allows so many tries for each request, without a wait, and does what a test says when it hears how one ended.</summary>
internal sealed class CountedTries(int most = 1) : IRetryStrategy
{
    private int _heard;

    /// <summary>Gets the number of the call, from one on.</summary>
    public Action<int>? InEnded { get; init; }

    /// <summary>Before each other try. With zero, there is no wait at all.</summary>
    public TimeSpan Wait { get; init; }

    public TimeSpan? WaitBefore(RetryContext next) =>
        next.FailedTries >= most ? null
        : next.FailedTries > 0 ? Wait
        : TimeSpan.Zero;

    public void Ended(RetryContext what, TryResult result) => InEnded?.Invoke(Interlocked.Increment(ref _heard));
}

/// <summary>
/// Our own server and a client for it, for many partitions, read one after another. Each connection takes a port of the machine, which stays taken for a while
/// after the connection is closed. A test that reads thousands of partitions with a server for each can use up all of them.
/// </summary>
internal sealed class PartitionServer : IAsyncDisposable
{
    private readonly StorageServer _server;
    private readonly HttpClient _client;
    private Func<ServerRequest, ServerAnswer?> _answer = static _ => null;

    public PartitionServer()
    {
        _server = new StorageServer(request => Volatile.Read(ref _answer)(request));
        _client = ToServer.Client(_server.Port);
    }

    /// <summary>How many connections have been opened so far.</summary>
    public int Connections => _server.Connections;

    /// <summary>From now on, the server gives these answers.</summary>
    /// <returns>The client.</returns>
    public HttpClient Begin(Func<ServerRequest, ServerAnswer?> answer)
    {
        Volatile.Write(ref _answer, answer);
        return _client;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
    }
}

/// <summary>Partition 0 of a hub in a container of our own server, listed and read as Spruit does it.</summary>
internal static class StoredPartition
{
    private const string Beginning = "contoso/orders/0/";
    private const string Tag = "0x8D";

    /// <summary>So long a joined read waits for the hub's first event.</summary>
    public static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(7);

    /// <summary>
    /// How long a joined read waits at the end of the files. The next listing comes long before each other time is over, and no two times are over at one moment.
    /// </summary>
    public static readonly WaitTimes Wait = new(
        BetweenLists: TimeSpan.FromSeconds(1),
        BetweenChecks: TimeSpan.FromSeconds(11.5),
        Silence: TimeSpan.FromSeconds(30.25)
    );

    /// <summary>So few that most lists have several pages.</summary>
    private const int EntriesOfAPage = 2;

    private static readonly Uri s_address = new("https://account.example/files");

    private static readonly NameFormat s_format = NameFormat
        .Create(NameFormat.Default, "contoso", "orders", out _)
        .ShouldNotBeNull();

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The name of the file at this place of the list.</summary>
    public static string NameAt(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{Beginning}2026/12/17/22/{index / 60:D2}/{index % 60:D2}.avro");

    /// <summary>Lists the entries, and lets the test read them.</summary>
    /// <param name="entries">The server lists them from the last to the first, so nothing rests on their order there.</param>
    /// <param name="how">How they are read.</param>
    /// <param name="read">The test.</param>
    /// <returns>All requests but those for the listing.</returns>
    public static async Task<IReadOnlyList<ServerRequest>> ReadAsync(
        IReadOnlyList<StoredEntry> entries,
        PartitionRead how,
        Func<StorageFilesReader, Task> read
    )
    {
        await using PartitionServer server = new();
        return await ReadAsync(server, entries, how, read);
    }

    /// <summary>The same from a server that other partitions are read from too. The read before this one is over.</summary>
    public static async Task<IReadOnlyList<ServerRequest>> ReadAsync(
        PartitionServer server,
        IReadOnlyList<StoredEntry> entries,
        PartitionRead how,
        Func<StorageFilesReader, Task> read
    )
    {
        ConcurrentQueue<ServerRequest> asked = new();
        HttpClient connection = server.Begin(request =>
        {
            asked.Enqueue(request);
            return AnswerTo(entries, how, request);
        });
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        StorageFilesReader reader = new(
            await ListAsync(container, how.Listed).WaitAsync(s_longEnough, Cancel),
            how.Start,
            how.Limits,
            PartsOf(container, how),
            how.Stop ?? Cancel,
            how.Behind,
            how.AlsoUsesHub,
            how.Part
        );

        // The listing can have ended on this thread. Its methods, which hold the list, are then still below this one.
        await Task.Yield();
        await read(reader).WaitAsync(s_longEnough, Cancel);

        ServerRequest[] requests = [.. asked.Where(request => request.Query("comp") is not "list")];
        // Each of them: another version's bytes must not come.
        requests
            .Where(request => request.Method is "GET")
            .ShouldAllBe(request => request.Headers["If-Match"] == $"\"{Tag}\"");
        return requests;
    }

    /// <summary>The same partition, read from the files and then from a hub.</summary>
    /// <param name="entries">The files.</param>
    /// <param name="how">How they are read. The size of the parts and the look at the list don't count here.</param>
    /// <param name="hub">The hub.</param>
    /// <param name="most">So many live messages may wait.</param>
    /// <param name="clock">For the hub.</param>
    /// <param name="read">The test. It gets the reader, or why there is no list of the files.</param>
    public static async Task JoinAsync(
        IReadOnlyList<StoredEntry> entries,
        PartitionRead how,
        IHubConnector hub,
        int most,
        TimeProvider clock,
        Func<PartitionReader?, ListingFailure?, Task> read
    )
    {
        await using StorageServer server = new(request =>
            request.Query("comp") is "list"
                ? how.Answer?.Invoke("", request) ?? AnswerTo(entries, how, request)
                : AnswerTo(entries, how, request)
        );
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        PartitionToRead partition = new("contoso.servicebus.windows.net", s_format, "$Default", "0");
        PartitionSources sources = new(
            PagesOf(container),
            ListBounds.Default,
            PartsOf(container, how),
            how.Limits,
            hub,
            new WaitingLimits(most, long.MaxValue),
            LiveCaseTests.MostEntries,
            how.AnswerTime ?? AnswerTime,
            how.Wait ?? Wait,
            how.HubStrategy ?? new CountedTries(),
            how.HubTimeout,
            new StorageMemory(),
            how.HubQuestion ?? new NothingGone(),
            clock
        );
        (PartitionReader? reader, ListingFailure? failure) = await PartitionReader
            .OpenAsync(partition, sources, how.Start, how.Stop ?? Cancel)
            .WaitAsync(s_longEnough, Cancel);
        // The reader isn't closed here, so that a test can see whether the reader does it by itself.
        await read(reader, failure).WaitAsync(s_longEnough, Cancel);
    }

    private static PartSource PartsOf(StorageContainer container, PartitionRead how) =>
        new(container, how.Strategy ?? new CountedTries(), new StorageMemory(), how.Limit, how.Clock)
        {
            Around = how.Around,
            AroundQuestion = how.AroundQuestion,
        };

    private static PageSource PagesOf(StorageContainer container) =>
        new(container, new CountedTries(), new StorageMemory(), Limit: null, TimeProvider.System);

    /// <summary>The name of the entry that a request is about.</summary>
    public static string NameIn(ServerRequest request) =>
        Uri.UnescapeDataString(request.Target.Split('?')[0])["/files/".Length..];

    private static async Task<PartitionListing> ListAsync(StorageContainer container, Action<PartitionListing>? listed)
    {
        PartitionNames names = new(s_format, "0");
        (PartitionListing? files, ListingFailure? failure) = await WholeListing.RunAsync(
            names,
            ListBounds.Default,
            PagesOf(container),
            Cancel
        );
        failure.ShouldBeNull();
        listed?.Invoke(files.ShouldNotBeNull());
        return files.ShouldNotBeNull();
    }

    private static ServerAnswer AnswerTo(IReadOnlyList<StoredEntry> entries, PartitionRead how, ServerRequest request)
    {
        if (request.Query("comp") is "list")
        {
            return PageOf(entries, request.Query("marker"));
        }
        string name = NameIn(request);
        if (how.Answer?.Invoke(name, request) is { } planned)
        {
            return planned;
        }
        // Storage has one entry with a name. If the listing gave two, the one with bytes is the file.
        StoredEntry entry = entries.Where(one => one.IsNamed(name)).MaxBy(one => one.Bytes.Length).ShouldNotBeNull();
        return entry.State is EntryState.Refused ? Refusal(403, "AuthorizationPermissionMismatch")
            : request.Method is "HEAD"
                ? PropertiesOf(entries.Where(one => one.IsNamed(name)).MinBy(one => one.Bytes.Length).ShouldNotBeNull())
            : entry.State is EntryState.Changed ? Refusal(412, "ConditionNotMet")
            : entry.State is EntryState.Gone ? Refusal(404, "BlobNotFound")
            : PartOf(entry.Bytes, request, entry.Tag);
    }

    /// <summary>An answer without what was asked for. The connection stays open for the next request.</summary>
    public static ServerAnswer Refusal(int status, string code) =>
        ServerAnswer.Of(status, headers: $"x-ms-error-code: {code}\r\n") with
        {
            KeepsOpen = true,
        };

    private static ServerAnswer PageOf(IReadOnlyList<StoredEntry> entries, string? marker)
    {
        int page = marker is null ? 0 : int.Parse(marker, CultureInfo.InvariantCulture);
        StoredEntry[] turned = [.. entries.Reverse()];
        string next =
            (page + 1) * EntriesOfAPage < turned.Length ? (page + 1).ToString(CultureInfo.InvariantCulture) : "";
        return ServerAnswer.Of(
            200,
            ListingText.Page(next, turned.Skip(page * EntriesOfAPage).Take(EntriesOfAPage).Select(TextOf))
        ) with
        {
            KeepsOpen = true,
        };
    }

    private static string TextOf(StoredEntry entry)
    {
        string text = ListingText.Blob(
            entry.Name,
            entry.Bytes.Length,
            entry.State is EntryState.Archived ? "Archive" : "Hot",
            entry.State is EntryState.NoETag ? "" : entry.Tag ?? Tag
        );
        string length = string.Create(
            CultureInfo.InvariantCulture,
            $"<Content-Length>{entry.Bytes.Length}</Content-Length>"
        );
        return entry.State is EntryState.NoLength or EntryState.NoLengthAnywhere
            ? text.Replace(length, "", StringComparison.Ordinal)
            : text;
    }

    private static ServerAnswer PropertiesOf(StoredEntry entry) =>
        entry.State is EntryState.Gone
            ? Refusal(404, "BlobNotFound")
            : new ServerAnswer(
                200,
                [],
                (
                    entry.State is EntryState.NoETagInTheAnswer
                        ? ""
                        : $"ETag: \"{(entry.State is EntryState.Changed ? "0x8E" : Tag)}\"\r\n"
                )
                    + (
                        entry.State is EntryState.NoLengthAnywhere
                            ? ""
                            : string.Create(CultureInfo.InvariantCulture, $"Content-Length: {entry.Bytes.Length}\r\n")
                    )
                    + $"x-ms-resource-type: {(entry.State is EntryState.Folder ? "directory" : "file")}\r\n",
                GivesLength: false,
                KeepsOpen: true
            );

    /// <summary>The bytes that a request asks for.</summary>
    public static ServerAnswer PartOf(byte[] file, ServerRequest request, string? tag = null)
    {
        string[] ends = request.Headers["x-ms-range"]["bytes=".Length..].Split('-');
        int first = int.Parse(ends[0], CultureInfo.InvariantCulture);
        int last = int.Parse(ends[1], CultureInfo.InvariantCulture);
        return new ServerAnswer(
            206,
            [file[first..(last + 1)]],
            string.Create(
                CultureInfo.InvariantCulture,
                $"ETag: \"{tag ?? Tag}\"\r\nContent-Range: bytes {first}-{last}/{file.Length}\r\n"
            ),
            KeepsOpen: true
        );
    }
}
