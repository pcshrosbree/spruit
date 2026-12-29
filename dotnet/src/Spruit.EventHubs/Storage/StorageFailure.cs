using System.Net.Sockets;
using Azure;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// The one place that turns whatever goes wrong into Spruit's own values. It looks at what the try has seen, and not at the exception that
/// comes out of the library: a step of the program can sit in between, and its text can hold anything that a server has sent.
/// </summary>
internal static class StorageFailure
{
    /// <inheritdoc cref="LackOfMemory.IsIn"/>
    public static bool IsLackOfMemory(Exception exception) => LackOfMemory.IsIn(exception);

    /// <summary>What a try is for which there was not enough memory.</summary>
    /// <param name="current">The try.</param>
    public static TryAnswer<StorageAnswer<T>> WithoutMemory<T>(StorageTry current) =>
        Over<T>(AnswerFault.NoMemory, current);

    /// <summary>What a try is that has brought nothing.</summary>
    /// <param name="current">The try.</param>
    public static TryAnswer<StorageAnswer<T>> Of<T>(StorageTry current)
    {
        if (current.LacksMemory)
        {
            // A step of the program can catch it, and let something else come out.
            return WithoutMemory<T>(current);
        }
        if (current.Fault is { } fault)
        {
            return Over<T>(fault, current);
        }
        if (current.HasNoToken)
        {
            return Again<T>(RetryFailure.NoToken, current);
        }
        if (current.Head is not { } head)
        {
            return WithoutAnswer<T>(current);
        }
        if (head.IsSuccess)
        {
            return AfterSuccess<T>(current);
        }
        return head.Status switch
        {
            // The request for a part asks for one version of the file alone. With the code for the archive tier, somebody has to bring the file back first.
            412 when current.Part is not null && head.Error is not ServiceError.BlobArchived => Over<T>(
                AnswerFault.Changed,
                current
            ),
            429 or 503 => Again<T>(RetryFailure.Busy, current, current.RequestedWait),
            408 or 500 or 502 or 504 => Again<T>(RetryFailure.ServerError, current, current.RequestedWait),
            404 when current.Part is not null && head.Error is ServiceError.BlobNotFound => Over<T>(
                AnswerFault.Gone,
                current
            ),
            // Whatever its code says (decision 0122, point 5).
            404 when current.AsksForKind => Over<T>(AnswerFault.Gone, current),
            // This speaks of the token, whatever else it says, and that has to be dropped (decision 0124, point 5).
            401 => Over<T>(AnswerFault.Refused, current),
            _ when current.Part is not null && head.Error is ServiceError.BlobArchived => Over<T>(
                AnswerFault.InArchiveTier,
                current
            ),
            _ => Over<T>(AnswerFault.Refused, current),
        };
    }

    /// <summary>
    /// Not even a status has come. .NET's client says how far it got, and the library hands that on inside its own exception. Only what
    /// shows that the connection failed or broke is worth another try. Anything else would come back each time.
    /// </summary>
    private static TryAnswer<StorageAnswer<T>> WithoutAnswer<T>(StorageTry current)
    {
        if (current.Failure is not RequestFailedException { InnerException: HttpRequestException failure })
        {
            return Over<T>(AnswerFault.Unexpected, current);
        }
        return failure.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => Again<T>(RetryFailure.HostNotFound, current),
            // .NET counts this one as a failure to connect: the name is there, but has no address.
            HttpRequestError.ConnectionError
                when failure.InnerException is SocketException { SocketErrorCode: SocketError.NoData } => Again<T>(
                RetryFailure.HostNotFound,
                current
            ),
            HttpRequestError.ConnectionError => Again<T>(RetryFailure.NoConnection, current),
            // The note counts only here. Otherwise it can come from a further connection, which the client was still opening for this try
            // while a kept one brought the answer.
            HttpRequestError.SecureConnectionError => Again<T>(
                RetryFailure.NoConnection,
                current,
                certificate: current.Certificate
            ),
            // The last one means that the status line and the headers are too long together. Rust's client cannot tell such an answer from one that is no HTTP (decision 0120).
            HttpRequestError.ResponseEnded
            or HttpRequestError.HttpProtocolError
            or HttpRequestError.InvalidResponse
            or HttpRequestError.ConfigurationLimitExceeded => Again<T>(RetryFailure.BrokenOff, current),
            // So .NET tells of a connection that is reset.
            HttpRequestError.Unknown when failure.InnerException is IOException => Again<T>(
                RetryFailure.BrokenOff,
                current
            ),
            _ => Over<T>(AnswerFault.Unexpected, current),
        };
    }

    /// <summary>Storage has said that all went well.</summary>
    private static TryAnswer<StorageAnswer<T>> AfterSuccess<T>(StorageTry current)
    {
        // The second one means that the headers behind the body are too long.
        if (
            current.Failure
            is IOException
                or HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded }
        )
        {
            // Any wait that came with it is left out: storage was not busy, and some of the time may be over.
            return Again<T>(RetryFailure.BrokenOff, current);
        }
        if (current.Failure is not null)
        {
            // Something else went wrong while the bytes came. The page is not to blame.
            return Over<T>(AnswerFault.Unexpected, current);
        }
        if (current.WasAskedAgain)
        {
            return Over<T>(AnswerFault.SentAgain, current);
        }
        // The library has not been able to read what Spruit had let through.
        return Over<T>(current.Kind is RequestKind.ListFiles ? AnswerFault.NoListing : AnswerFault.Unexpected, current);
    }

    /// <summary>No other try. A lack of memory is no answer, whoever has noted it, such as the program's credential in the middle of the try.</summary>
    private static TryAnswer<StorageAnswer<T>> Over<T>(AnswerFault fault, StorageTry current) =>
        new(
            new TryOutcome(null, LacksMemory: fault is AnswerFault.NoMemory),
            new StorageAnswer<T>(fault, current.Head)
        );

    private static TryAnswer<StorageAnswer<T>> Again<T>(
        RetryFailure failure,
        StorageTry current,
        TimeSpan? requestedWait = null,
        CertificateRefusal? certificate = null
    ) =>
        new(
            new TryOutcome(failure, current.Head?.Status, requestedWait),
            new StorageAnswer<T>(fault: null, current.Head, certificate)
        );
}
