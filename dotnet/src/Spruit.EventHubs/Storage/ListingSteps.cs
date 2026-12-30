using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Spruit.EventHubs.Storage;

/// <summary>What a listing needs next, or how it has ended.</summary>
internal enum ListingStep
{
    /// <summary>The page at <see cref="ListingSteps.Marker"/>.</summary>
    AskForPage,

    /// <summary>Nothing. All pages are there.</summary>
    Complete,

    /// <summary>It has failed: its pages lead round in a circle. Somebody has to act.</summary>
    Circle,
}

/// <summary>
/// Which page of a listing comes next, and when a listing goes back to a page that was there already (ITEM-24, decisions 0111 and 0135). It is told what each page has
/// brought, and says what to do. It sends nothing and has no clock.
/// </summary>
internal sealed class ListingSteps
{
    /// <summary>Of so many pages, each marker leaves a fingerprint. That takes 5 MB at most.</summary>
    public const int PagesWithFingerprint = 100_000;

    /// <summary>It is made anew for each listing, so that nobody outside can choose two markers with the same fingerprint.</summary>
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(HMACSHA256.HashSizeInBytes);
    private readonly HashSet<ulong> _fingerprints = [];

    /// <summary>
    /// One marker of a page behind those. It is replaced after 1, 2, 4, 8 and so on further pages. In a circle, one of them stays long enough for the way round to come back
    /// to it. So every circle is found in which a marker always leads to the same page, and no other marker has to be kept.
    /// </summary>
    private string? _remembered;

    /// <summary>How many pages with a marker have come behind those with a fingerprint.</summary>
    private long _laterPages;
    private long _nextToRemember = 1;

    /// <summary>What to do now. After a failure or the end, it stays so.</summary>
    public ListingStep Step { get; private set; }

    /// <summary>Where the next page begins, in storage's own words. Null for the first page.</summary>
    public string? Marker { get; private set; }

    /// <summary>All entries of the page have been taken.</summary>
    /// <param name="next">Where the page says that the next one begins. Null if it is the last.</param>
    /// <exception cref="OutOfMemoryException">There is not enough memory for another fingerprint.</exception>
    public void PageIsOver(string? next)
    {
        Debug.Assert(Step is ListingStep.AskForPage);
        string? own = Marker;
        Marker = next;
        if (next is null)
        {
            Step = ListingStep.Complete;
            return;
        }
        ulong fingerprint = FingerprintOf(next);
        // It is compared before it can take another one's place.
        if (
            _fingerprints.Contains(fingerprint)
            || string.Equals(next, own, StringComparison.Ordinal)
            || string.Equals(next, _remembered, StringComparison.Ordinal)
        )
        {
            Step = ListingStep.Circle;
        }
        else if (_fingerprints.Count < PagesWithFingerprint)
        {
            _fingerprints.Add(fingerprint);
        }
        else if (++_laterPages == _nextToRemember)
        {
            _remembered = next;
            _nextToRemember *= 2;
        }
    }

    /// <summary>64 bits that stand for a marker in this listing alone. Neither they nor the marker go into a log or an error: a marker can hold a file's name.</summary>
    internal ulong FingerprintOf(string marker)
    {
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_key, Encoding.Unicode.GetBytes(marker), hash);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }
}
