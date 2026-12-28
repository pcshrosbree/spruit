using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Storage;

/// <summary>What storage says about an entry of a listing when Spruit asks for its properties.</summary>
/// <param name="IsFolder">It is a real folder (decision 0122, points 3 and 4).</param>
/// <param name="Length">How many bytes it has. Null if the answer has no length that counts.</param>
/// <param name="ETag">Its version, without quotes. Null if the answer has none that counts.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct EntryProperties(bool IsFolder, long? Length, string? ETag);

/// <summary>Why no part of a listed file is asked for.</summary>
internal enum FileObstacle
{
    /// <summary>The listing says that it is in the archive tier. It has to be restored first.</summary>
    InArchiveTier,

    /// <summary>The listing has no ETag that counts. Every request for a part has to name it.</summary>
    NoETag,

    /// <summary>No address means this name and no other.</summary>
    NoAddress,

    /// <summary>Neither the listing nor storage's answer about the entry says how long it is.</summary>
    NoLength,

    /// <summary>It is empty, and nobody knows whether that is the listed version.</summary>
    NoETagInTheAnswer,

    /// <summary>The listed version has the length 0 in the listing, and a greater one in the answer. Nobody can tell which one is wrong.</summary>
    LengthsDisagree,

    /// <summary>It is empty, and it is no longer the listed version.</summary>
    Changed,
}

/// <summary>Whether a listed file is read. It decides before the first request for a part.</summary>
/// <param name="File">What to read. An empty file is damaged, and the decoder says so without a request. Null if there is an obstacle.</param>
/// <param name="Obstacle">Why it is not read. Null if it is.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct FileStart(StoredFile? File, FileObstacle? Obstacle)
{
    /// <summary>Decides about an entry that is no folder.</summary>
    /// <param name="listed">The entry.</param>
    /// <param name="address">Where it is. Null if no address means its name.</param>
    /// <param name="said">What storage has said about it. Null if nobody has asked, as for a listed length above 0.</param>
    public static FileStart Of(ListedBlob listed, EntryAddress? address, EntryProperties? said)
    {
        if (listed.IsArchived)
        {
            return new FileStart(null, FileObstacle.InArchiveTier);
        }
        if (listed.ETag is not { } tag)
        {
            return new FileStart(null, FileObstacle.NoETag);
        }
        if (address is null)
        {
            return new FileStart(null, FileObstacle.NoAddress);
        }
        if ((listed.Length ?? said?.Length) is not { } length)
        {
            return new FileStart(null, FileObstacle.NoLength);
        }
        // With a byte to ask for, the first part shows whether it is the listed version.
        FileObstacle? obstacle = length == 0 ? ObstacleOfAnEmptyFile(tag, said) : null;
        return obstacle is null
            ? new FileStart(new StoredFile(listed.Name, address, tag, length), null)
            : new FileStart(null, obstacle);
    }

    /// <summary>What has to happen before such a file can be read (ITEM-22).</summary>
    public static FileFailureKind KindOf(FileObstacle obstacle) =>
        obstacle switch
        {
            FileObstacle.NoETag => FileFailureKind.CannotBeRead,
            FileObstacle.Changed => FileFailureKind.Changed,
            _ => FileFailureKind.SomebodyHasToAct,
        };

    /// <summary>No part is asked for, so nothing but this answer shows a change.</summary>
    private static FileObstacle? ObstacleOfAnEmptyFile(string listed, EntryProperties? said) =>
        said?.ETag is not { } tag ? FileObstacle.NoETagInTheAnswer
        : !string.Equals(tag, listed, StringComparison.Ordinal) ? FileObstacle.Changed
        : said?.Length > 0 ? FileObstacle.LengthsDisagree
        : null;
}
