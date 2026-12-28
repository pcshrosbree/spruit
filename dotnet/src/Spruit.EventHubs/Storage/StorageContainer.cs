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
    /// <param name="clock">Tells the time of day.</param>
    public StorageContainer(Uri address, TokenCredential credential, HttpClient connection, TimeProvider clock) =>
        _client = new BlobContainerClient(address, credential, OptionsFor(connection, clock));

    /// <summary>Asks for one page, once. The task does not fail: each failure is a value.</summary>
    /// <param name="prefix">All names begin so.</param>
    /// <param name="from">The first name that can come, or one before it. Null to begin with the first of all.</param>
    /// <param name="marker">Where the page begins, as the page before it says. Null for the first page.</param>
    /// <param name="silence">Is told when bytes of the answer come.</param>
    /// <param name="stop">Gives the request up.</param>
    public Task<TryAnswer<StorageAnswer<ListingPage>>> ListAsync(
        string prefix,
        string? from,
        string? marker,
        ISilence silence,
        CancellationToken stop
    ) => AskAsync(new StorageTry(RequestKind.ListFiles, silence), () => PageAsync(prefix, from, marker, stop));

    /// <summary>The address of an entry, for every request about it.</summary>
    /// <param name="name">Its whole name, as a listing gives it.</param>
    /// <returns>Null if no address can mean this name. The entry must not be passed over without a word.</returns>
    public EntryAddress? AddressOf(string name) => EntryAddress.Of(_client, name);

    /// <summary>
    /// Asks once whether an entry is a folder. A listing does not say so in a way that the library hands on, and gives a folder the length
    /// zero. The task does not fail: each failure is a value.
    /// </summary>
    /// <param name="entry">From <see cref="AddressOf"/>.</param>
    /// <param name="silence">Is told when bytes of the answer come.</param>
    /// <param name="stop">Gives the request up.</param>
    public static Task<TryAnswer<StorageAnswer<bool>>> IsFolderAsync(
        EntryAddress entry,
        ISilence silence,
        CancellationToken stop
    ) => AskAsync(new StorageTry(RequestKind.ReadFile, silence), async () =>
        {
            Response<BlobProperties> properties = await entry
                .Client.GetPropertiesAsync(cancellationToken: stop)
                .ConfigureAwait(false);
            using Response answer = properties.GetRawResponse();
            // Only an account with folders has the header.
            return new StorageAnswer<bool>(
                answer.Headers.TryGetValue("x-ms-resource-type", out string? type)
                    && string.Equals(type, "directory", StringComparison.OrdinalIgnoreCase)
            );
        });

    /// <summary>Runs one try, and lets none of the library's exceptions out.</summary>
    private static async Task<TryAnswer<StorageAnswer<T>>> AskAsync<T>(
        StorageTry current,
        Func<Task<StorageAnswer<T>>> ask
    )
    {
        using IDisposable scope = current.Begin();
        try
        {
            StorageAnswer<T> answer = await ask().ConfigureAwait(false);
            // A step of the program can return a good answer although the try has recorded a failure.
            return current.IsGood
                ? new TryAnswer<StorageAnswer<T>>(new TryOutcome(null), answer with { Head = current.Head })
                : StorageFailure.Of<T>(current);
        }
#pragma warning disable CA1031 // Behind this, only Spruit's own values are left, whatever the library throws.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return StorageFailure.IsLackOfMemory(exception)
                ? StorageFailure.WithoutMemory<T>(current)
                : StorageFailure.Of<T>(current);
        }
    }

    private async Task<StorageAnswer<ListingPage>> PageAsync(
        string prefix,
        string? from,
        string? marker,
        CancellationToken stop
    )
    {
        GetBlobsOptions options = new() { Prefix = prefix, StartFrom = from };
        IAsyncEnumerator<Page<BlobItem>> pages = _client
            .GetBlobsAsync(options, stop)
            .AsPages(marker, ListingBody.MostEntries)
            .GetAsyncEnumerator(stop);
        await using (pages.ConfigureAwait(false))
        {
            // Only the first of them: a further page would be a request of its own, with tries of its own.
            await pages.MoveNextAsync().ConfigureAwait(false);
            // A page that leads to itself would never come to an end.
            return
                PageOf(pages.Current) is { } page
                && (page.Next is null || !string.Equals(page.Next, marker, StringComparison.Ordinal))
                ? new StorageAnswer<ListingPage>(page)
                : new StorageAnswer<ListingPage>(null, AnswerFault.NoListing);
        }
    }

    /// <returns>Null if an entry has an empty name or a negative length.</returns>
    private static ListingPage? PageOf(Page<BlobItem> page)
    {
        ListedBlob[] blobs = new ListedBlob[page.Values.Count];
        for (int i = 0; i < blobs.Length; i++)
        {
            BlobItem item = page.Values[i];
            if (string.IsNullOrEmpty(item.Name) || item.Properties.ContentLength < 0)
            {
                return null;
            }
            blobs[i] = new ListedBlob(
                item.Name,
                item.Properties.ContentLength,
                BareTag(item.Properties.ETag?.ToString("G")),
                // Letter by letter, as in Rust. The library's own comparison takes small letters too.
                string.Equals(item.Properties.AccessTier?.ToString(), "Archive", StringComparison.Ordinal)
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
    /// send a request again, but for the one after a demand to sign in.
    /// </summary>
    internal static BlobClientOptions OptionsFor(HttpClient connection, TimeProvider clock)
    {
        // A name can begin with a slash. Without it, the address would mean another entry.
        BlobClientOptions options = new()
        {
            Transport = new HttpClientTransport(connection),
            TrimBlobNameSlashes = false,
        };
        // One rule decides about every retry and every time limit, and it is Spruit's (decision 0072, point 3).
        options.Retry.MaxRetries = 0;
        options.RetryPolicy = null;
        options.Retry.NetworkTimeout = Timeout.InfiniteTimeSpan;
        // Spruit reports its requests itself (decision 0099, point 5).
        options.Diagnostics.IsLoggingEnabled = false;
        options.Diagnostics.IsDistributedTracingEnabled = false;
        options.AddPolicy(new TryPolicy(clock), HttpPipelinePosition.BeforeTransport);
        return options;
    }
}
