using System.Globalization;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Storage;

namespace Spruit.EventHubs.Reading;

/// <summary>Files and hub begin with two events that don't fit together, so nobody can tell which one is the earliest.</summary>
/// <param name="FirstOfFiles">The first event of the files.</param>
/// <param name="FirstOfHub">The first event of the hub.</param>
/// <param name="OffsetInHub">The offset of the hub's event. Null if the event can't be read.</param>
internal sealed record BeginningsDiffer(Reference FirstOfFiles, EventPosition FirstOfHub, string? OffsetInHub)
{
    /// <summary>Without the offsets: each can be any text.</summary>
    public override string ToString() => $"{FirstOfFiles}, {FirstOfHub}";
}

/// <summary>
/// By the hub's own answers, it hasn't come as far as an event of the files, or its newest event has that one's number and another time. Within one history that can't be, since
/// Capture writes only what the hub has had. Nobody can tell why it is so: the hub can have been made again, or have lost its newest events, or each answer was old (decision 0164).
/// </summary>
/// <param name="InFiles">The event of the files that was compared. Its time is null if it can't be used.</param>
/// <param name="NewestOfHub">The hub's newest event, by its own answer. Null if the partition never had one.</param>
internal sealed record HubIsBehind(EventFields InFiles, Reference? NewestOfHub)
{
    /// <summary>Without the offsets: each can be any text. The times are whole, since the two can differ by a millisecond.</summary>
    public override string ToString()
    {
        string inFiles = InFiles.Position is { } own
            ? TextOf(own)
            : InFiles.Number.ToString(CultureInfo.InvariantCulture);
        return $"{inFiles} in the files, {(NewestOfHub is { } newest ? TextOf(newest.Position) : "no event ever")} in the hub";
    }

    private static string TextOf(EventPosition one) =>
        string.Create(CultureInfo.InvariantCulture, $"{one.SequenceNumber} of {one.EnqueuedTime:O}");
}

/// <summary>
/// Two events count as of two histories of the partition. By their numbers one comes behind the other, and it is more than ten seconds earlier. Or they have the same number and two times.
/// </summary>
/// <param name="Known">The event of the checkpoint, or the first one of the files behind it.</param>
/// <param name="KnownIn">Where that one is. Null if it is the checkpoint's: neither the files nor the hub has shown it.</param>
/// <param name="Found">The first event behind the checkpoint in the files, or in the hub.</param>
/// <param name="FoundIn">Where that one is.</param>
internal sealed record HistoriesDiffer(Reference Known, ReadOrigin? KnownIn, Reference Found, ReadOrigin FoundIn);

/// <summary>Neither the hub nor the files have an event that fits a start at an offset (ITEM-19, ITEM-22).</summary>
/// <param name="HasHubAnswered">The hub has given an event, and it was another one. Otherwise it has given none in the time for that, and can still have the one.</param>
/// <param name="OtherNumber">The number of the first event that has the offset and not the number of the start, in the hub or else in the files. Null if none was met.</param>
/// <param name="Files">Which files could not be read to their end.</param>
internal sealed record OffsetNotFound(bool HasHubAnswered, long? OtherNumber, FilesFailure Files);

/// <summary>Why a read of a partition from files and hub has ended. It has one of the reasons, and nothing of an event's contents.</summary>
internal sealed record PartitionFailure
{
    /// <summary>A file could not be had. Null for the other reasons.</summary>
    public StorageFilesFailure? Files { get; init; }

    /// <summary>The hub could not be read, or has another event under the number of the files' last one. Null for the other reasons.</summary>
    public LiveFailure? Hub { get; init; }

    /// <summary>The files could not be listed again. Null for the other reasons.</summary>
    public ListingFailure? Listing { get; init; }

    /// <summary>The read could not begin, since files and hub don't fit together. Null for the other reasons.</summary>
    public BeginningsDiffer? Beginnings { get; init; }

    /// <summary>The read could not begin, since what the hub says of its newest event doesn't fit an event of the files. Null for the other reasons.</summary>
    public HubIsBehind? Behind { get; init; }

    /// <summary>The read could not go on from its checkpoint, since what stands behind it is of another history. Null for the other reasons.</summary>
    public HistoriesDiffer? Histories { get; init; }

    /// <summary>The read could not begin, since no event fits its offset. Null for the other reasons.</summary>
    public OffsetNotFound? Offset { get; init; }

    /// <summary>
    /// The read was to begin behind this event. The files have it as their last one, and the hub doesn't have it. Spruit can't wait there for the next one yet. Null for the other
    /// reasons.
    /// </summary>
    public EventPosition? NothingBehind { get; init; }

    /// <summary>
    /// The hub has given no event in the time for that. Without a last event, the read could not begin: the hub can hold older events than the files, or none at all, and
    /// Spruit can't tell the two apart yet. With one, no file has come for a long time although the hub had a later event, and now the hub says nothing either.
    /// </summary>
    public bool IsHubSilent { get; init; }

    /// <summary>
    /// The reader has seen this event in the origin that it doesn't read: before its first event, or at a look at the end of the files. The other origin goes past it without
    /// having it, and no gap item says so, so the read ends before that. Null for the other reasons.
    /// </summary>
    public EventPosition? Missed { get; init; }

    /// <summary>The number of the last event that the program has had, wherever it came from. Null if there is none.</summary>
    public long? LastSequenceNumber { get; init; }
}
