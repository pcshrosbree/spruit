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
    /// 0075).
    /// </summary>
    FileUnreadable,
}
