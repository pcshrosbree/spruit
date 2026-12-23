namespace Spruit.EventHubs.Capture;

/// <summary>
/// Bounds that apply whatever a Capture file holds. Every length and count is also checked against the bytes that
/// are there.
/// </summary>
/// <remarks>
/// The defaults are guesses that let through every file seen so far. The final names and values are open
/// (https://github.com/pcshrosbree/spruit/issues/20).
/// </remarks>
internal sealed record CaptureLimits
{
    /// <summary>The defaults.</summary>
    public static CaptureLimits Default { get; } = new();

    /// <summary>Most entries in the header's metadata map.</summary>
    public long MaxMetadataEntries { get; init; } = 64;

    /// <summary>Longest metadata key or value, in bytes. The writer schema is one such value.</summary>
    public int MaxMetadataEntryBytes { get; init; } = 64 * 1024;

    /// <summary>Most records in one block.</summary>
    public long MaxBlockRecords { get; init; } = 1024 * 1024;

    /// <summary>Largest block, in bytes as stored.</summary>
    public int MaxBlockBytes { get; init; } = 128 * 1024 * 1024;

    /// <summary>
    /// Largest <c>deflate</c> block, in bytes once decompressed. An array holds at most <see cref="Array.MaxLength"/> bytes, so
    /// a limit of that or more works as one byte less.
    /// </summary>
    public int MaxDecompressedBlockBytes { get; init; } = 128 * 1024 * 1024;

    /// <summary>
    /// Most that a <c>deflate</c> block may grow when it is decompressed, as a multiple of its stored size. The default is
    /// the most that deflate can reach, so it refuses no valid block.
    /// </summary>
    public int MaxCompressionRatio { get; init; } = 1032;

    /// <summary>
    /// Most bytes that all blocks of a <c>deflate</c> file may take together once decompressed. It bounds the work that a
    /// small file can cause, not the memory: one block is in memory at a time.
    /// </summary>
    public long MaxDecompressedFileBytes { get; init; } = 1024 * 1024 * 1024;

    /// <summary>Most entries in one of an event's two property maps.</summary>
    public long MaxMapEntries { get; init; } = 16 * 1024;

    /// <summary>Most that the events of one block may count: their values, and a charge for each event and property.</summary>
    public long MaxBatchBytes { get; init; } = 512 * 1024 * 1024;
}
