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
}
