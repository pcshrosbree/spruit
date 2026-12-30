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
