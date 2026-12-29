using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// A container in storage, and the one place that sends requests to it (decision 0118, point 1). Whoever needs something from it
/// takes the work that is made here, so that a layer can stand around it. The methods behind that send one request each, or two if storage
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
        new(RequestKind.ListFiles, _address, _signIn, (report, stop) => ListAsync(prefix, from, marker, report, stop));

    /// <summary>The question what an entry is, with all its tries.</summary>
    /// <param name="entry">From <see cref="AddressOf"/>.</param>
    public StorageWork<EntryProperties> PropertiesWork(EntryAddress entry) =>
        new(RequestKind.ReadFile, entry.Address, _signIn, (report, stop) => PropertiesAsync(entry, report, stop));

    /// <summary>The request for a part of a file. <see cref="PartRequest"/> runs it, and nobody else.</summary>
    /// <param name="part">What is asked for.</param>
    /// <param name="progress">How far it has come. Each try asks for what is missing when it begins.</param>
    public StorageWork<int> PartWork(FilePart part, PartProgress progress) =>
        new(RequestKind.ReadFile, part.Entry.Address, _signIn, (report, stop) =>
        {
            // In this order. Whatever stands around the request can let it through only when its try was given up and the next one has begun. That one is not its
            // own, and it was told to stop before the next one could begin.
            PartProgress.Try one = progress.Current;
            return stop.IsCancellationRequested
                ? Task.FromResult(new TryAnswer<StorageAnswer<int>>(new TryOutcome(RetryFailure.NoAnswer)))
                : PartAsync(part, one, report, stop);
        });

    /// <summary>Asks for one page, once. The task does not fail: each failure is a value.</summary>
    /// <param name="prefix">All names begin so.</param>
    /// <param name="from">The first name that can come, or one before it. Null to begin with the first of all.</param>
    /// <param name="marker">Where the page begins, as the page before it says. Null for the first page.</param>
    /// <param name="report">Is told when bytes of the answer come.</param>
    /// <param name="stop">Gives the request up.</param>
    public Task<TryAnswer<StorageAnswer<ListingPage>>> ListAsync(
        string prefix,
        string? from,
        string? marker,
        ITryReport report,
        CancellationToken stop
    ) => ListAsync(new StorageTry(RequestKind.ListFiles, report), prefix, from, marker, stop);

    private Task<TryAnswer<StorageAnswer<ListingPage>>> ListAsync(
        StorageTry current,
        string prefix,
        string? from,
        string? marker,
        CancellationToken stop
    ) => AskAsync(current, credential =>
        {
            GetBlobsOptions options = ListingOptions(prefix, from);
#pragma warning disable RS0030 // This is the one place that sends requests to storage.
            IAsyncEnumerator<Page<BlobItem>> pages = new BlobContainerClient(_address, credential, _options)
                .GetBlobsAsync(options, stop)
                .AsPages(marker, ListingBody.MostEntries)
                .GetAsyncEnumerator(stop);
#pragma warning restore RS0030
            return PageAsync(pages, current);
        });

    /// <summary>The address of an entry, for every request about it.</summary>
    /// <param name="name">Its whole name, as a listing gives it.</param>
    /// <returns>Null if no address can mean this name. The entry must not be passed over without a word.</returns>
    public EntryAddress? AddressOf(string name) => EntryAddress.Of(_address, name);

    /// <summary>
    /// Asks once whether an entry is a folder. A listing does not say so in a way that the library hands on, and gives a folder the length
    /// zero. The task does not fail: each failure is a value.
    /// </summary>
    /// <param name="entry">From <see cref="AddressOf"/>.</param>
    /// <param name="report">Is told when bytes of the answer come.</param>
    /// <param name="stop">Gives the request up.</param>
    public Task<TryAnswer<StorageAnswer<EntryProperties>>> PropertiesAsync(
        EntryAddress entry,
        ITryReport report,
        CancellationToken stop
    )
    {
        StorageTry current = new(RequestKind.ReadFile, report) { AsksForKind = true };
        return AskAsync(current, async credential =>
        {
#pragma warning disable RS0030 // This is the one place that sends requests to storage.
            Response<BlobProperties> properties = await new BlobClient(entry.Address, credential, _options)
                .GetPropertiesAsync(cancellationToken: stop)
                .ConfigureAwait(false);
#pragma warning restore RS0030
            properties.GetRawResponse().Dispose();
            return new StorageAnswer<EntryProperties>(current.Properties);
        });
    }

    /// <summary>Asks once for what is missing of a part. The bytes go to their place while they come. The task does not fail: each failure is a value.</summary>
    /// <returns>How many bytes this try has brought, if it has brought all that were missing.</returns>
    private Task<TryAnswer<StorageAnswer<int>>> PartAsync(
        FilePart part,
        PartProgress.Try one,
        ITryReport report,
        CancellationToken stop
    )
    {
        StorageTry current = new(RequestKind.ReadFile, report) { Part = new PartBody(part, one, report) };
        int missing = part.Count - one.From;
        BlobDownloadOptions options = new()
        {
            Range = new HttpRange(part.From + one.From, missing),
            // In quotes, also if it is a star: without them, that would mean any version.
            Conditions = new BlobRequestConditions { IfMatch = new ETag($"\"{part.ETag}\"") },
            // With a checksum, storage would put a frame around the bytes.
            TransferValidation = new DownloadTransferValidationOptions
            {
                ChecksumAlgorithm = StorageChecksumAlgorithm.None,
            },
        };
        return AskAsync(current, async credential =>
        {
#pragma warning disable RS0030 // This is the one place that sends requests to storage.
            Response<BlobDownloadStreamingResult> answer = await new BlobClient(
                part.Entry.Address,
                credential,
                _options
            )
                .DownloadStreamingAsync(options, stop)
                .ConfigureAwait(false);
#pragma warning restore RS0030
            using Response raw = answer.GetRawResponse();
            // It is empty: the bytes are in their place by now.
            answer.Value.Dispose();
            return new StorageAnswer<int>(missing);
        });
    }

    /// <summary>Runs one try over a client of its own, and lets none of the library's exceptions out.</summary>
    private async Task<TryAnswer<StorageAnswer<T>>> AskAsync<T>(
        StorageTry current,
        Func<TryCredential, Task<StorageAnswer<T>>> ask
    )
    {
        if (_signIn.ForTry is not { } token)
        {
            return new TryAnswer<StorageAnswer<T>>(new TryOutcome(RetryFailure.NoToken));
        }
        TryAnswer<StorageAnswer<T>> result = await AskAsync(current, token.Text, ask).ConfigureAwait(false);
        if (result is { Outcome.Failure: null, Answer: { Fault: AnswerFault.Refused, Head.Status: 401 } })
        {
            // Also if this was the answer to a second request, with a token of its own: the first one was refused then too.
            _signIn.Refuse(token.Number);
        }
        return result;
    }

    private async Task<TryAnswer<StorageAnswer<T>>> AskAsync<T>(
        StorageTry current,
        string token,
        Func<TryCredential, Task<StorageAnswer<T>>> ask
    )
    {
        TryAnswer<StorageAnswer<T>> result;
        try
        {
            using IDisposable scope = current.Begin();
            StorageAnswer<T> answer = await ask(new TryCredential(current, token, _signIn)).ConfigureAwait(false);
            // A step of the program can return a good answer although the try has recorded a failure.
            result = current.IsGood
                ? new TryAnswer<StorageAnswer<T>>(new TryOutcome(null), answer with { Head = current.Head })
                : StorageFailure.Of<T>(current);
        }
#pragma warning disable CA1031 // Behind this, only Spruit's own values are left, whatever the library throws.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return Fails<T>(current, exception);
        }
        current.Ends();
        return result;
    }

    /// <summary>Ends a try that has failed. It isn't async, so that its finally runs also if the request couldn't even begin to wait.</summary>
    private static TryAnswer<StorageAnswer<T>> Fails<T>(StorageTry current, Exception exception)
    {
        try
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

    /// <summary>Takes the first page. A further one would be a request of its own, with tries of its own.</summary>
    /// <param name="pages">The library's. They are closed here.</param>
    /// <param name="current">The try. It keeps whether memory was lacking.</param>
    internal static async Task<StorageAnswer<ListingPage>> PageAsync(
        IAsyncEnumerator<Page<BlobItem>> pages,
        StorageTry current
    )
    {
        StorageAnswer<ListingPage> answer = new(AnswerFault.NoListing, head: null);
        await using (pages.ConfigureAwait(false))
        {
            try
            {
                await pages.MoveNextAsync().ConfigureAwait(false);
                if (PageOf(pages.Current) is { } page)
                {
                    answer = new StorageAnswer<ListingPage>(page);
                }
            }
            catch (Exception exception) when (current.KeepsLack(exception))
            {
                // The filter never says yes. It runs before the pages are closed: if that fails too, its exception comes out in the place of this one.
            }
        }
        return answer;
    }

    /// <summary>
    /// What the library is told about a listing. The form has to be named: Spruit reads a page in XML alone (ITEM-24), and what the library asks for by itself
    /// can change with its version.
    /// </summary>
    internal static GetBlobsOptions ListingOptions(string prefix, string? from) =>
        new()
        {
            Prefix = prefix,
            StartFrom = from,
            ResponseFormat = StorageResponseFormat.Xml,
        };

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
