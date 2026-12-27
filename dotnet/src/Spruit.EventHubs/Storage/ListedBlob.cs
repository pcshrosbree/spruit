using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Storage;

/// <summary>An entry of a listing, as storage gives it.</summary>
/// <param name="Name">The whole name. It is foreign text, and can be anything.</param>
/// <param name="Length">How many bytes it has. Null if the listing does not say. An empty file has zero, and so has a folder.</param>
/// <param name="ETag">Its version, without the quotes that HTTP puts around it. Null if the listing gives none.</param>
/// <param name="IsArchived">It is in the archive tier, where nothing can be read.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ListedBlob(string Name, long? Length, string? ETag, bool IsArchived);

/// <summary>One page of a listing.</summary>
/// <param name="Blobs">Its entries, in the order in which storage lists them.</param>
/// <param name="Next">Where the next page begins, in storage's own words. Null if this one is the last.</param>
internal sealed record ListingPage(IReadOnlyList<ListedBlob> Blobs, string? Next);

/// <summary>Why Spruit refuses an answer that says that all went well.</summary>
internal enum AnswerFault
{
    /// <summary>It is no listing, or a broken one.</summary>
    NoListing,

    /// <summary>It has more bytes, entries or parts than a page may have.</summary>
    TooLarge,
}

/// <summary>What came of asking for a page.</summary>
/// <param name="Page">The page. Null if the answer was refused.</param>
/// <param name="Fault">Why it was refused. Null if there is a page.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ListingAnswer(ListingPage? Page, AnswerFault? Fault);
