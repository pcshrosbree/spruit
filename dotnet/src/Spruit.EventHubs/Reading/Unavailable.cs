namespace Spruit.EventHubs.Reading;

/// <summary>Why none of a file's bytes can be had (ITEM-22).</summary>
internal enum Unavailable
{
    /// <summary>It has changed since it was listed.</summary>
    Changed,

    /// <summary>It is no longer there.</summary>
    Gone,

    /// <summary>It is in the archive tier, and has to be restored first.</summary>
    InArchiveTier,
}
