namespace Spruit.EventHubs.Reading;

/// <summary>
/// What a fault of a file means at a start that can pass over some files (ITEM-19, "A blob that cannot be read, at a start").
/// The first group in this order that has a file decides.
/// </summary>
internal enum FaultGroup
{
    /// <summary>The file has changed or gone.</summary>
    ChangedOrGone,

    /// <summary>The file can be sound, so it is not passed over.</summary>
    Refused,

    /// <summary>The file is damaged or in the archive tier. The start can carry on without it.</summary>
    CannotBeRead,
}

/// <summary>Tells the groups apart.</summary>
internal static class FaultGroups
{
    /// <summary>The group of a file with such a fault. A lack of memory is no fault of a file, and ends each search before anybody asks this.</summary>
    public static FaultGroup Of(FailureKind kind) =>
        kind switch
        {
            FailureKind.ChangedOrGone => FaultGroup.ChangedOrGone,
            FailureKind.Damaged or FailureKind.InArchiveTier => FaultGroup.CannotBeRead,
            _ => FaultGroup.Refused,
        };

    /// <summary>The group of a file that cannot be had.</summary>
    public static FaultGroup Of(Unavailable? why) =>
        why is Unavailable.InArchiveTier ? FaultGroup.CannotBeRead : FaultGroup.ChangedOrGone;

    /// <summary>The group of a file whose bytes are there.</summary>
    public static FaultGroup Of(CaptureError error) =>
        error
            is CaptureError.UnexpectedSchema
                or CaptureError.UnsupportedCodec
                or CaptureError.LimitExceeded
                or CaptureError.SequenceNumberNotRising
                or CaptureError.EnqueuedTimeUnusable
                or CaptureError.OffsetUnusable
            ? FaultGroup.Refused
            : FaultGroup.CannotBeRead;
}
