namespace Spruit.EventHubs;

/// <summary>
/// The names of the decoder's limits. There can be more later, so code that reads one has to cope with a value that it does not
/// know.
/// </summary>
/// <remarks>
/// <see cref="BatchBytes"/> is a count, and not the memory in use. A block can need far more memory than it counts, and far more
/// than its bytes in the file.
/// </remarks>
public enum CaptureLimitName
{
    /// <summary>
    /// Entries in the header's metadata.
    /// Today 64; this can change before the first release.
    /// </summary>
    MetadataEntries,

    /// <summary>
    /// Bytes in one key or value of the header's metadata. The schema is one such value.
    /// Today 64 KiB; this can change before the first release.
    /// </summary>
    MetadataEntryBytes,

    /// <summary>
    /// Records in one block.
    /// Today 1,048,576; this can change before the first release.
    /// </summary>
    BlockRecords,

    /// <summary>
    /// Bytes in one block, as stored.
    /// Today 128 MiB; this can change before the first release.
    /// </summary>
    BlockBytes,

    /// <summary>
    /// Bytes in one <c>deflate</c> block, decompressed.
    /// Today 128 MiB; this can change before the first release.
    /// </summary>
    DecompressedBlockBytes,

    /// <summary>
    /// Bytes in all blocks of a <c>deflate</c> file together, decompressed.
    /// Today 1 GiB; this can change before the first release.
    /// </summary>
    DecompressedFileBytes,

    /// <summary>
    /// Entries in one of an event's two property maps.
    /// Today 16,384; this can change before the first release.
    /// </summary>
    MapEntries,

    /// <summary>
    /// What the events of one block count: their values, and a fixed charge for each event and each property.
    /// Today 512 MiB; this can change before the first release.
    /// </summary>
    BatchBytes,
}
