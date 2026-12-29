using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>What has to happen before the bytes of a file can be had (ITEM-22).</summary>
internal enum FileFailureKind
{
    /// <summary>No answer came that Spruit can use, or no request went out. A later read may be able to.</summary>
    RequestFailed,

    /// <summary>A person has to change something, or restore the file from the archive tier.</summary>
    SomebodyHasToAct,

    /// <summary>The listing does not say which version of the file it means.</summary>
    CannotBeRead,

    /// <summary>The file is no longer the one that was listed.</summary>
    Changed,

    /// <summary>The file is no longer there.</summary>
    Gone,
}

/// <summary>Why bytes of a file cannot be had from storage. It has no text of the service or of a library.</summary>
/// <param name="Kind">What has to happen.</param>
/// <param name="End">How the request ended, how long it took and how often Spruit tried.</param>
/// <param name="Fault">What was wrong with the answer. Null if none came that counts.</param>
/// <param name="Head">The status, the known code and the request id of the last answer. Null if none came.</param>
/// <param name="Certificate">Why there was no connection, if the server's certificate was refused.</param>
/// <param name="Token">What came of the last look for a token.</param>
/// <param name="LastSequenceNumber">The number of the last event that the read has given. Null if there is none.</param>
internal sealed record FileFailure(
    FileFailureKind Kind,
    RequestEnd End,
    AnswerFault? Fault,
    AnswerHead? Head,
    CertificateRefusal? Certificate,
    TokenResult Token,
    long? LastSequenceNumber
)
{
    /// <summary>
    /// What goes before every failure of storage, for every kind of request, in this order: an exception of the program's strategy, a lack of memory, and the
    /// program's cancellation.
    /// </summary>
    /// <param name="request">How it ended.</param>
    /// <param name="token">What came of the last look for a token.</param>
    /// <param name="stop">The program's.</param>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public static void ThrowIfNoFailureOfStorage<T>(
        RequestResult<StorageAnswer<T>> request,
        TokenResult token,
        CancellationToken stop
    )
    {
        if (request.End is { Reason: RequestEndReason.StrategyThrew, Exception: { } thrown })
        {
            // It is the program's own.
            ExceptionDispatchInfo.Throw(thrown);
        }
        _ = request.HasAnswer(out StorageAnswer<T> answer);
        if (answer.Fault is AnswerFault.NoMemory || token.Fault is AnswerFault.NoMemory)
        {
#pragma warning disable CA2201, MA0012 // As in every other read (decisions 0043 and 0074). The runtime's own has ended the try, which hands on values alone.
            throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
        }
        stop.ThrowIfCancellationRequested();
    }

    /// <summary>Says why a request for a part has failed for good.</summary>
    /// <param name="failed">What it has brought.</param>
    /// <param name="last">The number of the last event that the read has given.</param>
    /// <param name="stop">The program's. If it has cancelled, that comes before any failure of storage.</param>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory. That is no failure of storage.</exception>
    public static FileFailure Of(PartResult failed, long? last, CancellationToken stop)
    {
        ThrowIfNoFailureOfStorage(failed.Request, failed.Token, stop);
        RequestEnd end = failed.Request.End;
        bool isAnswered = failed.Request.HasAnswer(out StorageAnswer<int> answer);
        FileFailureKind kind =
            !isAnswered ? FileFailureKind.RequestFailed
            : answer.Fault is AnswerFault.Changed ? FileFailureKind.Changed
            : answer.Fault is AnswerFault.Gone ? FileFailureKind.Gone
            : FileFailureKind.SomebodyHasToAct;
        StorageAnswer<int> said = isAnswered ? answer : failed.Request.LastFailed;
        return new FileFailure(kind, end, said.Fault, said.Head, said.Certificate, failed.Token, last);
    }
}
