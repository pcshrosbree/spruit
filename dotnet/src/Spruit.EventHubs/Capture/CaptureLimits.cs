namespace Spruit.EventHubs.Capture;

/// <summary>
/// Bounds that apply whatever a Capture file holds. Every length and count is also checked against the bytes that
/// are there.
/// </summary>
/// <remarks>
/// The defaults are guesses that let through every file seen so far, and are still open
/// (https://github.com/pcshrosbree/spruit/issues/20).
/// </remarks>
internal sealed record CaptureLimits
{
    /// <summary>
    /// The highest <see cref="MaxDecompressedBlockBytes"/>, one byte less than the longest array (CAP-31). Decompression needs that
    /// byte to see whether a stream goes on after the limit. The same in Rust.
    /// </summary>
    public const int HighestDecompressedBlockBytes = 2_147_483_590;

    /// <summary>The defaults.</summary>
    public static CaptureLimits Default { get; } = new();

    /// <summary>Most entries in the header's metadata map.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxMetadataEntries
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 64;

    /// <summary>
    /// Longest metadata key or value, in bytes. The writer schema is one such value. Reading a schema can take about 24 times its
    /// size in memory.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int MaxMetadataEntryBytes
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 64 * 1024;

    /// <summary>Most records in one block.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxBlockRecords
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 1024 * 1024;

    /// <summary>Largest block, in bytes as stored.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int MaxBlockBytes
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 128 * 1024 * 1024;

    /// <summary>
    /// Largest <c>deflate</c> block, in bytes once decompressed. At most <see cref="HighestDecompressedBlockBytes"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The value is negative, or more than <see cref="HighestDecompressedBlockBytes"/>.
    /// </exception>
    public int MaxDecompressedBlockBytes
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, HighestDecompressedBlockBytes);
            field = value;
        }
    } = 128 * 1024 * 1024;

    /// <summary>
    /// Most bytes that all blocks of a <c>deflate</c> file may take together once decompressed. It bounds the work that a
    /// small file can cause, not the memory: one block is in memory at a time.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxDecompressedFileBytes
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 1024 * 1024 * 1024;

    /// <summary>Most entries in one of an event's two property maps.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxMapEntries
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 16 * 1024;

    /// <summary>
    /// Most that the events of one block may count: their values, and a charge for each event and property. The memory that they
    /// take can be more than twice that, since text takes two bytes for each character.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxBatchBytes
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    } = 512 * 1024 * 1024;
}
