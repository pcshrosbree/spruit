using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Storage;

/// <summary>An entry of a listing, as storage gives it.</summary>
/// <param name="Name">The whole name. It is foreign text, and can be anything.</param>
/// <param name="Length">How many bytes it has. Null if the listing does not say. An empty file has zero, and so has a folder.</param>
/// <param name="ETag">Its version, without the quotes that HTTP puts around it. Null if the listing gives none that can be used.</param>
/// <param name="IsArchived">It is in the archive tier, where nothing can be read.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ListedBlob(string Name, long? Length, string? ETag, bool IsArchived);

/// <summary>One page of a listing.</summary>
/// <param name="Blobs">Its entries, in the order in which storage lists them.</param>
/// <param name="Next">Where the next page begins, in storage's own words. Null if this one is the last.</param>
internal sealed record ListingPage(IReadOnlyList<ListedBlob> Blobs, string? Next);
