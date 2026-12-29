using Spruit.EventHubs.Names;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>Why there is no list of a partition's files.</summary>
internal enum ListingFailureKind
{
    /// <summary>No answer came that Spruit can use, or no request went out. A later listing may be able to.</summary>
    RequestFailed,

    /// <summary>The request has ended without a page, and to ask again would not help. Somebody has to act.</summary>
    NoPage,

    /// <summary>The pages lead round in a circle. Somebody has to act.</summary>
    Circle,

    /// <summary>It has more files than Spruit takes, or their numbers or ETags are too long together. Somebody has to act.</summary>
    TooLong,
}

/// <summary>Why there is no list of a partition's files. It has no text of the service or of a library.</summary>
/// <param name="Kind">What is wrong.</param>
/// <param name="End">How the last request ended, how long it took and how often Spruit tried.</param>
/// <param name="Fault">What was wrong with the answer. Null if none came that counts, and if the pages were right.</param>
/// <param name="Head">The status, the known code and the request id of the last answer. Null if none came.</param>
/// <param name="Certificate">Why there was no connection, if the server's certificate was refused.</param>
/// <param name="Token">What came of the last look for a token.</param>
internal sealed record ListingFailure(
    ListingFailureKind Kind,
    RequestEnd End,
    AnswerFault? Fault,
    AnswerHead? Head,
    CertificateRefusal? Certificate,
    TokenResult Token
);

/// <summary>What all requests for the pages of a listing have in common.</summary>
/// <param name="Container">The container of the files.</param>
/// <param name="Strategy">The program's, or Spruit's own.</param>
/// <param name="Hub">What the hub remembers of storage.</param>
/// <param name="Limit">For one page with all its tries, and never for a whole listing (ITEM-24). Null for none.</param>
/// <param name="Clock">The clock.</param>
internal sealed record PageSource(
    StorageContainer Container,
    IRetryStrategy Strategy,
    StorageMemory Hub,
    TimeSpan? Limit,
    TimeProvider Clock
)
{
    /// <summary>Puts a layer for faults around what sends. Null for none.</summary>
    public Func<StorageWork<ListingPage>, IRequestWork<StorageAnswer<ListingPage>>>? Around { get; init; }

    /// <summary>Fetches one page, with all tries.</summary>
    /// <param name="beginning">All names begin so.</param>
    /// <param name="marker">Where the page begins, as the page before it says. Null for the first page.</param>
    /// <param name="stop">The program's.</param>
    /// <returns>How it ended, and what came of the last look for a token.</returns>
    public async Task<(RequestResult<StorageAnswer<ListingPage>> Request, TokenResult Token)> FetchAsync(
        string beginning,
        string? marker,
        CancellationToken stop
    )
    {
        StorageWork<ListingPage> sends = Container.PageWork(beginning, from: null, marker);
        RequestRun<StorageAnswer<ListingPage>> run = new(
            RequestKind.ListFiles,
            Around?.Invoke(sends) ?? sends,
            Strategy,
            Hub,
            Limit,
            Clock,
            stop
        );
        await run.RunAsync().ConfigureAwait(false);
        return (run.Take(), sends.Token);
    }
}

/// <summary>Lists the files of a partition once, page after page, with one request at a time.</summary>
internal static class WholeListing
{
    /// <summary>Asks for every page, and puts what they have in order. A page that is missing leaves no list: it could look like a whole one.</summary>
    /// <param name="names">Knows the names of the partition's files.</param>
    /// <param name="bounds">How long the list can get.</param>
    /// <param name="source">Where the pages come from.</param>
    /// <param name="stop">The program's.</param>
    /// <returns>The files in the order in which they are read, or why there is no list. One of the two is null.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public static async Task<(PartitionListing? Files, ListingFailure? Failure)> RunAsync(
        PartitionNames names,
        ListBounds bounds,
        PageSource source,
        CancellationToken stop
    )
    {
        string beginning = names.Beginning();
        PartitionListing files = new(names, bounds);
        ListingSteps steps = new();
        while (true)
        {
            (RequestResult<StorageAnswer<ListingPage>> request, TokenResult token) = await source
                .FetchAsync(beginning, steps.Marker, stop)
                .ConfigureAwait(false);
            if (!request.HasAnswer(out StorageAnswer<ListingPage> answer) || !answer.HasValue(out ListingPage? page))
            {
                return (null, WithoutPage(request, token, stop));
            }
            foreach (ListedBlob blob in page.Blobs)
            {
                _ = files.Add(blob);
                if (files.IsTooLong)
                {
                    return (null, OfPages(ListingFailureKind.TooLong, request, answer, token, stop));
                }
            }
            steps.PageIsOver(page.Next);
            if (steps.Step is ListingStep.Circle)
            {
                return (null, OfPages(ListingFailureKind.Circle, request, answer, token, stop));
            }
            if (steps.Step is ListingStep.Complete)
            {
                files.PutInOrder(stop.ThrowIfCancellationRequested);
                return (files, null);
            }
        }
    }

    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory. That is no failure of storage.</exception>
    private static ListingFailure WithoutPage(
        RequestResult<StorageAnswer<ListingPage>> request,
        TokenResult token,
        CancellationToken stop
    )
    {
        FileFailure.ThrowIfNoFailureOfStorage(request, token, stop);
        bool isAnswered = request.HasAnswer(out StorageAnswer<ListingPage> answer);
        StorageAnswer<ListingPage> said = isAnswered ? answer : request.LastFailed;
        return new ListingFailure(
            isAnswered ? ListingFailureKind.NoPage : ListingFailureKind.RequestFailed,
            request.End,
            said.Fault,
            said.Head,
            said.Certificate,
            token
        );
    }

    /// <summary>Each page was right by itself, and all together are no list.</summary>
    /// <exception cref="OperationCanceledException">The program has cancelled. That goes before the failure, as long as nobody has heard of it (ITEM-24).</exception>
    private static ListingFailure OfPages(
        ListingFailureKind kind,
        RequestResult<StorageAnswer<ListingPage>> request,
        StorageAnswer<ListingPage> last,
        TokenResult token,
        CancellationToken stop
    )
    {
        stop.ThrowIfCancellationRequested();
        return new ListingFailure(kind, request.End, Fault: null, last.Head, Certificate: null, token);
    }
}
