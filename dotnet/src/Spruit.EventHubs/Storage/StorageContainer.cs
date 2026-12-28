using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// A container in storage, and the one place that sends requests to it (decision 0118, point 1). Whoever needs something from it
/// takes the work that is made here, so that a layer can stand around it. The two methods behind that send one request each, or two if storage
/// demands a sign-in.
/// </summary>
internal sealed class StorageContainer
{
    private readonly Uri _address;
    private readonly StorageSignIn _signIn;
    private readonly BlobClientOptions _options;

    /// <param name="address">The container's address.</param>
    /// <param name="signIn">Holds the token, and gets another one if storage demands it.</param>
    /// <param name="connection">From <see cref="StorageConnection"/>. It stays the caller's, and has to live as long as this.</param>
    /// <param name="clock">Tells the time of day.</param>
    public StorageContainer(Uri address, StorageSignIn signIn, HttpClient connection, TimeProvider clock)
    {
        _address = address;
        _signIn = signIn;
        _options = OptionsFor(address, connection, clock);
    }

    /// <summary>The request for one page, with all its tries.</summary>
    /// <param name="prefix">All names begin so.</param>
    /// <param name="from">The first name that can come, or one before it. Null to begin with the first of all.</param>
    /// <param name="marker">Where the page begins, as the page before it says. Null for the first page.</param>
    public StorageWork<ListingPage> PageWork(string prefix, string? from, string? marker) =>
        new(RequestKind.ListFiles, _address, _signIn, (silence, stop) =>
            ListAsync(prefix, from, marker, silence, stop)
        );

    /// <summary>The question whether an entry is a folder, with all its tries.</summary>
    /// <param name="entry">From <see cref="AddressOf"/>.</param>
    public StorageWork<bool> FolderWork(EntryAddress entry) =>
        new(RequestKind.ReadFile, entry.Address, _signIn, (silence, stop) => IsFolderAsync(entry, silence, stop));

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
    ) =>
        AskAsync(new StorageTry(RequestKind.ListFiles, silence), credential =>
#pragma warning disable RS0030 // This is the one place that sends requests to storage.
            PageAsync(new BlobContainerClient(_address, credential, _options), prefix, from, marker, stop)
#pragma warning restore RS0030
        );

    /// <summary>The address of an entry, for every request about it.</summary>
    /// <param name="name">Its whole name, as a listing gives it.</param>
    /// <returns>Null if no address can mean this name. The entry must not be passed over without a word.</returns>
    public EntryAddress? AddressOf(string name) => EntryAddress.Of(_address, name);

    /// <summary>
    /// Asks once whether an entry is a folder. A listing does not say so in a way that the library hands on, and gives a folder the length
    /// zero. The task does not fail: each failure is a value.
    /// </summary>
    /// <param name="entry">From <see cref="AddressOf"/>.</param>
    /// <param name="silence">Is told when bytes of the answer come.</param>
    /// <param name="stop">Gives the request up.</param>
    public Task<TryAnswer<StorageAnswer<bool>>> IsFolderAsync(
        EntryAddress entry,
        ISilence silence,
        CancellationToken stop
    ) => AskAsync(new StorageTry(RequestKind.ReadFile, silence), async credential =>
        {
#pragma warning disable RS0030 // This is the one place that sends requests to storage.
            Response<BlobProperties> properties = await new BlobClient(entry.Address, credential, _options)
                .GetPropertiesAsync(cancellationToken: stop)
                .ConfigureAwait(false);
#pragma warning restore RS0030
            using Response answer = properties.GetRawResponse();
            // Only an account with folders has the header.
            return new StorageAnswer<bool>(
                answer.Headers.TryGetValue("x-ms-resource-type", out string? type)
                    && string.Equals(type, "directory", StringComparison.OrdinalIgnoreCase)
            );
        });

    /// <summary>Runs one try over a client of its own, and lets none of the library's exceptions out.</summary>
    private async Task<TryAnswer<StorageAnswer<T>>> AskAsync<T>(
        StorageTry current,
        Func<TryCredential, Task<StorageAnswer<T>>> ask
    )
    {
        if (_signIn.Token is not { } token)
        {
            return new TryAnswer<StorageAnswer<T>>(new TryOutcome(RetryFailure.NoToken));
        }
        TryAnswer<StorageAnswer<T>> result = await AskAsync(current, token, ask).ConfigureAwait(false);
        if (result is { Outcome.Failure: null, Answer: { Fault: AnswerFault.Refused, Head.Status: 401 } })
        {
            // Also if this was the answer to a second request, with a token of its own: the first one was refused then too.
            _signIn.Refuse(token);
        }
        return result;
    }

    private async Task<TryAnswer<StorageAnswer<T>>> AskAsync<T>(
        StorageTry current,
        string token,
        Func<TryCredential, Task<StorageAnswer<T>>> ask
    )
    {
        try
        {
            using IDisposable scope = current.Begin();
            StorageAnswer<T> answer = await ask(new TryCredential(current, token, _signIn)).ConfigureAwait(false);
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
        finally
        {
            current.Ends();
        }
    }

    private static async Task<StorageAnswer<ListingPage>> PageAsync(
#pragma warning disable RS0030 // This is the one place that sends requests to storage.
        BlobContainerClient client,
#pragma warning restore RS0030
        string prefix,
        string? from,
        string? marker,
        CancellationToken stop
    )
    {
        GetBlobsOptions options = new() { Prefix = prefix, StartFrom = from };
#pragma warning disable RS0030 // This is the one place that sends requests to storage.
        IAsyncEnumerator<Page<BlobItem>> pages = client
            .GetBlobsAsync(options, stop)
            .AsPages(marker, ListingBody.MostEntries)
            .GetAsyncEnumerator(stop);
#pragma warning restore RS0030
        await using (pages.ConfigureAwait(false))
        {
            // Only the first of them: a further page would be a request of its own, with tries of its own.
            await pages.MoveNextAsync().ConfigureAwait(false);
            // A page that leads to itself would never come to an end.
            return
                PageOf(pages.Current) is { } page
                && (page.Next is null || !string.Equals(page.Next, marker, StringComparison.Ordinal))
                ? new StorageAnswer<ListingPage>(page)
                : new StorageAnswer<ListingPage>(AnswerFault.NoListing, head: null);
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
    /// <returns>
    /// Null for an empty one, for one with a quote anywhere else, and for one with a character that is not a visible one of ASCII. HTTP
    /// has no place for such a character in an ETag, or does not say which bytes it is, and an ETag is for the header of a request.
    /// </returns>
    private static string? BareTag(string? tag)
    {
        ReadOnlySpan<char> bare = tag;
        if (bare.Length > 1 && bare[0] == '"' && bare[^1] == '"')
        {
            bare = bare[1..^1];
        }
        bool isUsable = !bare.IsEmpty && !bare.Contains('"') && !bare.ContainsAnyExceptInRange('!', '~');
        return isUsable ? bare.ToString() : null;
    }

    /// <summary>
    /// Sets all that Spruit relies on. A program can change the library's defaults for the whole process, with variables of the
    /// environment too. Steps that it has added there cannot be taken out. <see cref="TryPolicy"/> comes after them, and lets none of them
    /// send a request again, but for the one after a demand to sign in.
    /// </summary>
    internal static BlobClientOptions OptionsFor(Uri address, HttpClient connection, TimeProvider clock)
    {
        BlobClientOptions options = new() { Transport = new HttpClientTransport(connection) };
        // One rule decides about every retry and every time limit, and it is Spruit's (decision 0072, point 3).
        options.Retry.MaxRetries = 0;
        options.RetryPolicy = null;
        options.Retry.NetworkTimeout = Timeout.InfiniteTimeSpan;
        // Spruit reports its requests itself (decision 0099, point 5).
        options.Diagnostics.IsLoggingEnabled = false;
        options.Diagnostics.IsDistributedTracingEnabled = false;
        options.AddPolicy(new TryPolicy(address, clock), HttpPipelinePosition.BeforeTransport);
        return options;
    }
}
