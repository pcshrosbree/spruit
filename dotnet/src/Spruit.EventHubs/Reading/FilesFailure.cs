namespace Spruit.EventHubs.Reading;

/// <summary>
/// Why a read of a partition's files ended, if no file is at fault for what its bytes hold: a file cannot be had, the offset
/// at which the read is to start was not found, or the files disagree with a checkpoint.
/// </summary>
internal sealed record FilesFailure
{
    private FilesFailure() { }

    /// <summary>Why a file's bytes cannot be had. Null for the other two reasons.</summary>
    public Unavailable? Why { get; private init; }

    /// <summary>The file, if it cannot be had. Null too if the name could hold a secret.</summary>
    public string? FileName { get; private init; }

    /// <summary>The sequence number of the last event that the read has given, or null if there is none.</summary>
    public long? LastSequenceNumber { get; private init; }

    /// <summary>
    /// The sequence number at which a new read can start behind the file, or null if the reader found none (ITEM-22).
    /// </summary>
    public long? NewStart { get; init; }

    /// <summary>
    /// If the offset was not found, the files that could not be read to their end. The event can be in any of them.
    /// </summary>
    public IReadOnlyList<string> UnreadFiles { get; private init; } = [];

    /// <summary>
    /// If the files disagree with a checkpoint, its event and theirs (ITEM-18, "A mismatch" and "Another history").
    /// </summary>
    public Mismatch? Mismatch { get; private init; }

    /// <summary>For a checkpoint with which the files disagree.</summary>
    public static FilesFailure Of(Mismatch mismatch) => new() { Mismatch = mismatch };

    /// <summary>For a file that cannot be had. As a second safeguard, its name is made safe.</summary>
    public static FilesFailure OfFile(string name, Unavailable why, long? last) =>
        new()
        {
            Why = why,
            FileName = CaptureFormatException.WithoutSecrets(name),
            LastSequenceNumber = last,
        };

    /// <summary>For an offset that was not found. The names are made safe too.</summary>
    public static FilesFailure OffsetNotFound(IEnumerable<string> unread) =>
        new()
        {
            UnreadFiles =
            [
                .. unread.Select(name =>
                    CaptureFormatException.WithoutSecrets(name) ?? "a file whose name is left out"
                ),
            ],
        };
}
