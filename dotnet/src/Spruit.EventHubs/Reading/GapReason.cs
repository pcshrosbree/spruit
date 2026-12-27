namespace Spruit.EventHubs.Reading;

/// <summary>Which check has failed (ITEM-18).</summary>
internal enum GapReason
{
    /// <summary>
    /// <c>files-continuity-unproven</c>: a number lies between two files that follow each other (decision 0071).
    /// </summary>
    FilesContinuityUnproven,

    /// <summary><c>start-unavailable</c>: the read was to start at a number that is before every event in the files.</summary>
    StartUnavailable,

    /// <summary>
    /// <c>file-unreadable</c>: the read was to start after the last event, which can be in a file that cannot be read (decision
    /// 0075). Or the event of a checkpoint can be in such a file, and the program has chosen to go past it (decision 0076).
    /// </summary>
    FileUnreadable,

    /// <summary>
    /// <c>files-position-missing</c>: the files have gone past the event of a checkpoint and do not hold it.
    /// </summary>
    FilesPositionMissing,

    /// <summary>
    /// <c>position-unproven</c>: the files hold an event with the number and time of a checkpoint's and another offset. It is probably
    /// the same one, and the read goes on by it (decision 0098).
    /// </summary>
    PositionUnproven,

    /// <summary>
    /// <c>position-mismatch</c>: the files hold another event under the number of a checkpoint's, or another history of the
    /// partition (decision 0097). The read ends with it.
    /// </summary>
    PositionMismatch,
}
