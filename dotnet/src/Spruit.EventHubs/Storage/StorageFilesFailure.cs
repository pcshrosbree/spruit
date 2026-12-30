using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// Why a read of a partition's files from storage has ended, if no byte of a file is at fault. It has no text of the service or of a library.
/// </summary>
/// <param name="Kind">What has to happen before the file can be read. Null if no file is at fault: then <see cref="Files"/> is there.</param>
/// <param name="FileName">The file. Null if the name could hold a secret, or is too long.</param>
/// <param name="ShownName">The name for the error's text. It is cut if it is long, and null if it could hold a secret.</param>
/// <param name="Request">How the request has failed. Null if <paramref name="Obstacle"/> says why none went out for the file's bytes.</param>
/// <param name="Obstacle">Why no part of the file was asked for. Null if a request has failed.</param>
/// <param name="LastSequenceNumber">The number of the last event that the program has been given. Null if there is none.</param>
/// <param name="NewStart">The number at which a new read can start behind the file (ITEM-22). Null if none was found.</param>
internal sealed record StorageFilesFailure(
    FileFailureKind? Kind,
    string? FileName,
    string? ShownName,
    FileFailure? Request,
    FileObstacle? Obstacle,
    long? LastSequenceNumber,
    long? NewStart
)
{
    /// <summary>
    /// The offset at which the read was to start is in none of the files that could be read, or the files disagree with a checkpoint. This says all there is, names
    /// included. Null for a file that can't be had.
    /// </summary>
    public FilesFailure? Files { get; private init; }

    /// <summary>For an offset that was not found, or files that disagree with a checkpoint.</summary>
    /// <param name="files">What the search has met.</param>
    public static StorageFilesFailure Of(FilesFailure files) =>
        new(
            Kind: null,
            FileName: null,
            ShownName: null,
            Request: null,
            Obstacle: null,
            LastSequenceNumber: null,
            NewStart: null
        )
        {
            Files = files,
        };
}
