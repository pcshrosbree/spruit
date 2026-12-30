using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// What a failure of the decoder is for <see cref="FilesSteps{TError}"/>, and what the program gets of a fault that has ended the read. The same for files from
/// memory and from storage.
/// </summary>
internal static class FilesErrors
{
    /// <summary>What the rules hear of an exception.</summary>
    /// <param name="fault">A <see cref="CaptureFormatException"/> or an <see cref="OutOfMemoryException"/>.</param>
    public static FailureKind KindOf(Exception fault) =>
        fault is not CaptureFormatException format
            ? FailureKind.NoMemory
            : format.Error switch
            {
                CaptureError.LimitExceeded => FailureKind.SomebodyHasToAct,
                CaptureError.UnexpectedSchema or CaptureError.UnsupportedCodec => FailureKind.CannotBeUsed,
                _ => FailureKind.Damaged,
            };

    /// <summary>Where a new read can start, for the error. The same event must not come twice. If the numbers begin again, a lower one is another event.</summary>
    /// <param name="fault">What has ended the read.</param>
    /// <param name="lastGiven">The number of the last event that the program has been given. Null if there is none.</param>
    public static long? NewStartOf<TError>(in FilesFault<TError> fault, long? lastGiven)
        where TError : class =>
        fault.BeginsAgain || lastGiven is null || fault.NewStart > lastGiven ? fault.NewStart : null;

    /// <summary>The error for an event that cannot be used, or the one of the decoder, with all that the program is told.</summary>
    /// <param name="fault">What has ended the read.</param>
    /// <param name="error">What the decoder has thrown. Null if it was nothing, or if it is no fault of a file.</param>
    /// <param name="file">The file's whole name. It is made safe.</param>
    /// <param name="lastGiven">The number of the last event that the program has been given. Null if there is none.</param>
    /// <returns>Null if neither an event nor the bytes of the file are at fault.</returns>
    public static CaptureFormatException? Of<TError>(
        in FilesFault<TError> fault,
        CaptureFormatException? error,
        string file,
        long? lastGiven
    )
        where TError : class
    {
        if (fault.Event is EventAtFault found)
        {
            error = CaptureFormatException.OfEvent(
                CaptureFileReader.ErrorOf(found.Fault),
                found.Block,
                found.Place,
                found.Number,
                lastGiven
            );
        }
        if (error is not null)
        {
            error.SetFile(file);
            error.SetLast(lastGiven);
            error.NewStart = NewStartOf(fault, lastGiven);
        }
        return error;
    }
}
