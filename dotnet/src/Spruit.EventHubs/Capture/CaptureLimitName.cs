namespace Spruit.EventHubs.Capture;

/// <summary>
/// The names of the decoder's limits (CAP-31). There can be more later, so code that reads one has to cope with a value that
/// it does not know.
/// </summary>
internal enum CaptureLimitName
{
    /// <summary><see cref="CaptureLimits.MaxMetadataEntries"/>.</summary>
    MetadataEntries,

    /// <summary><see cref="CaptureLimits.MaxMetadataEntryBytes"/>.</summary>
    MetadataEntryBytes,

    /// <summary><see cref="CaptureLimits.MaxBlockRecords"/>.</summary>
    BlockRecords,

    /// <summary><see cref="CaptureLimits.MaxBlockBytes"/>.</summary>
    BlockBytes,

    /// <summary><see cref="CaptureLimits.MaxDecompressedBlockBytes"/>.</summary>
    DecompressedBlockBytes,

    /// <summary><see cref="CaptureLimits.MaxDecompressedFileBytes"/>.</summary>
    DecompressedFileBytes,

    /// <summary><see cref="CaptureLimits.MaxMapEntries"/>.</summary>
    MapEntries,

    /// <summary><see cref="CaptureLimits.MaxBatchBytes"/>.</summary>
    BatchBytes,
}
