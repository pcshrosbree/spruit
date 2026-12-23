namespace Spruit.EventHubs;

/// <summary>
/// The names of the decoder's limits (CAP-31). There can be more later, so code that reads one has to cope with a value that
/// it does not know.
/// </summary>
public enum CaptureLimitName
{
    /// <summary>Entries in the header's metadata.</summary>
    MetadataEntries,

    /// <summary>Bytes in one key or value of the header's metadata. The schema is one such value.</summary>
    MetadataEntryBytes,

    /// <summary>Records in one block.</summary>
    BlockRecords,

    /// <summary>Bytes in one block, as stored.</summary>
    BlockBytes,

    /// <summary>Bytes in one <c>deflate</c> block, decompressed.</summary>
    DecompressedBlockBytes,

    /// <summary>Bytes in all blocks of a <c>deflate</c> file together, decompressed.</summary>
    DecompressedFileBytes,

    /// <summary>Entries in one of an event's two property maps.</summary>
    MapEntries,

    /// <summary>What the events of one block count: their values, and a fixed charge for each event and each property.</summary>
    BatchBytes,
}
