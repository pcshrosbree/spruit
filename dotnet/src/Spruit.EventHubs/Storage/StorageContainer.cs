using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>A container in storage. Each call here sends one request, or two if storage demands a sign-in.</summary>
internal sealed class StorageContainer
{
    private readonly BlobContainerClient _client;

    /// <summary>A client of Spruit's own, in which the library decides nothing by itself.</summary>
    /// <param name="address">The container's address.</param>
    /// <param name="credential">Gives the tokens.</param>
    /// <param name="connection">From <see cref="StorageConnection"/>. It stays the caller's, and has to live as long as this.</param>
    public StorageContainer(Uri address, TokenCredential credential, HttpClient connection) =>
        _client = new BlobContainerClient(address, credential, OptionsFor(connection));

    /// <summary>Asks for one page, once.</summary>
    /// <param name="prefix">All names begin so.</param>
    /// <param name="from">The first name that can come, or one before it. Null to begin with the first of all.</param>
    /// <param name="marker">Where the page begins, as the page before it says. Null for the first page.</param>
    /// <param name="silence">Is told when bytes of the answer come.</param>
    /// <param name="stop">Gives the request up.</param>
    /// <returns>The page, or why the answer was refused.</returns>
    /// <remarks>If the request fails, the library's exception comes out as it is. Its text must not reach a program.</remarks>
    public async Task<ListingAnswer> ListAsync(
        string prefix,
        string? from,
        string? marker,
        ISilence silence,
        CancellationToken stop
    )
    {
        StorageTry current = new(silence);
        using IDisposable scope = current.Begin();
        GetBlobsOptions options = new() { Prefix = prefix, StartFrom = from };
        IAsyncEnumerator<Page<BlobItem>> pages = _client
            .GetBlobsAsync(options, stop)
            .AsPages(marker, ListingBody.MostEntries)
            .GetAsyncEnumerator(stop);
        await using (pages.ConfigureAwait(false))
        {
            try
            {
                // Only the first of them: a further page would be a request of its own, with tries of its own.
                await pages.MoveNextAsync().ConfigureAwait(false);
                return PageOf(pages.Current) is { } page
                    ? new ListingAnswer(page, null)
                    : new ListingAnswer(null, AnswerFault.NoListing);
            }
            catch (IOException) when (current.Fault is not null)
            {
                return new ListingAnswer(null, current.Fault);
            }
        }
    }

    /// <returns>Null if an entry has an empty name.</returns>
    private static ListingPage? PageOf(Page<BlobItem> page)
    {
        ListedBlob[] blobs = new ListedBlob[page.Values.Count];
        for (int i = 0; i < blobs.Length; i++)
        {
            BlobItem item = page.Values[i];
            if (string.IsNullOrEmpty(item.Name))
            {
                return null;
            }
            blobs[i] = new ListedBlob(
                item.Name,
                item.Properties.ContentLength,
                BareTag(item.Properties.ETag?.ToString("G")),
                item.Properties.AccessTier == AccessTier.Archive
            );
        }
        return new ListingPage(blobs, string.IsNullOrEmpty(page.ContinuationToken) ? null : page.ContinuationToken);
    }

    /// <summary>An ETag without its pair of quotes, if it has one.</summary>
    /// <returns>Null for an empty one, and for one with a quote anywhere else: nobody knows which version that means.</returns>
    private static string? BareTag(string? tag)
    {
        ReadOnlySpan<char> bare = tag;
        if (bare.Length > 1 && bare[0] == '"' && bare[^1] == '"')
        {
            bare = bare[1..^1];
        }
        return bare.IsEmpty || bare.Contains('"') ? null : bare.ToString();
    }

    /// <summary>
    /// Sets all that Spruit relies on. A program can change the library's defaults for the whole process, with variables of the
    /// environment too. Steps that it has added there cannot be taken out. <see cref="TryPolicy"/> comes after them, and lets none of them
    /// send a request again.
    /// </summary>
    internal static BlobClientOptions OptionsFor(HttpClient connection)
    {
        BlobClientOptions options = new() { Transport = new HttpClientTransport(connection) };
        // One rule decides about every retry and every time limit, and it is Spruit's (decision 0072, point 3).
        options.Retry.MaxRetries = 0;
        options.RetryPolicy = null;
        options.Retry.NetworkTimeout = Timeout.InfiniteTimeSpan;
        // Spruit reports its requests itself (decision 0099, point 5).
        options.Diagnostics.IsLoggingEnabled = false;
        options.Diagnostics.IsDistributedTracingEnabled = false;
        options.AddPolicy(new TryPolicy(), HttpPipelinePosition.BeforeTransport);
        return options;
    }
}
