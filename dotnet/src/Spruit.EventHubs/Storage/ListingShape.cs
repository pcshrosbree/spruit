using System.Xml;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// How the elements of a listing stand to each other. The library takes what it finds first, and passes over the rest without a word. So
/// a part that Spruit uses may stand only once in its place, but for the entries, and a list, an entry and a marker have one place where
/// they can stand.
/// </summary>
internal sealed class ListingShape
{
    /// <summary>The parts that Spruit uses. Each stands once at most in its place.</summary>
    [Flags]
    private enum Parts
    {
        None = 0,
        Blobs = 1,
        NextMarker = 2,
        Name = 4,
        Properties = 8,
        ETag = 16,
        Length = 32,
        Tier = 64,
    }

    private const Parts OfAnEntry = Parts.Name | Parts.Properties;

    /// <summary>These hold a text and no element.</summary>
    private const Parts Values = Parts.NextMarker | Parts.Name | Parts.ETag | Parts.Length | Parts.Tier;

    /// <summary>
    /// So many levels of elements a page has at most, more than any listing has (decision 0120). Code that goes from each element into the
    /// next one can run out of stack if there are too many, and that ends the whole program.
    /// </summary>
    private const int MostLevels = 16;

    /// <summary>What has been seen on the page, and of the present entry.</summary>
    private Parts _page;
    private Parts _entry = OfAnEntry;

    /// <summary>The element of depth one, and of depth three, in which the reader stands. None for one that Spruit does not use.</summary>
    private Parts _section;
    private Parts _inEntry;

    /// <summary>
    /// How deep the value stands in which the reader is. Null if it is in none. Every way out of a value leads to <see cref="IsNew"/>, which
    /// sets it again, before an element can stand deeper.
    /// </summary>
    private int? _valueDepth;

    /// <summary>How many entries have begun.</summary>
    public int Entries { get; private set; }

    /// <summary>At the end: there was a list, and its last entry has all that it needs.</summary>
    public bool IsWhole => _page.HasFlag(Parts.Blobs) && IsEntryWhole;

    private bool IsEntryWhole => (_entry & OfAnEntry) == OfAnEntry;

    /// <summary>Takes the next element.</summary>
    /// <returns>False if it cannot stand there.</returns>
    public bool Fits(XmlReader reader)
    {
        // The outermost element has the depth zero.
        if (reader.Depth >= MostLevels || reader.Depth > _valueDepth || HasNamespace(reader))
        {
            return false;
        }
        string name = reader.Name;
        if (!IsInItsPlace(name, reader.Depth))
        {
            return false;
        }
        switch (reader.Depth)
        {
            case 0:
                return string.Equals(name, "EnumerationResults", StringComparison.Ordinal);
            case 1:
                _section = name switch
                {
                    "Blobs" => Parts.Blobs,
                    "NextMarker" => Parts.NextMarker,
                    _ => Parts.None,
                };
                return IsNew(ref _page, _section, reader.Depth);
            case 2 when _section is Parts.Blobs:
                bool isSound = IsEntryWhole && string.Equals(name, "Blob", StringComparison.Ordinal);
                _entry = Parts.None;
                Entries++;
                return isSound;
            case 3 when _section is Parts.Blobs:
                _inEntry = name switch
                {
                    "Name" => Parts.Name,
                    "Properties" => Parts.Properties,
                    _ => Parts.None,
                };
                return IsNew(ref _entry, _inEntry, reader.Depth);
            case 4 when _section is Parts.Blobs && _inEntry is Parts.Properties:
                Parts property = name switch
                {
                    "Etag" => Parts.ETag,
                    "Content-Length" => Parts.Length,
                    "AccessTier" => Parts.Tier,
                    _ => Parts.None,
                };
                return IsNew(ref _entry, property, reader.Depth);
            default:
                return true;
        }
    }

    /// <summary>
    /// Whether a text can stand here. The library passes over one that stands between the parts of a listing. So a list that holds a message
    /// in place of entries would look like an empty one.
    /// </summary>
    public bool CanHoldText(int depth) =>
        depth switch
        {
            1 => false,
            2 or 3 => _section is not Parts.Blobs,
            4 => _section is not Parts.Blobs || _inEntry is not Parts.Properties,
            _ => true,
        };

    /// <summary>
    /// Whether the element or one of its attributes has a prefix, or it names a namespace. A listing has none of that, and the libraries of
    /// the two languages would treat it in different ways (decision 0120).
    /// </summary>
    private static bool HasNamespace(XmlReader reader)
    {
        bool has = reader.Prefix.Length > 0;
        while (!has && reader.MoveToNextAttribute())
        {
            has = reader.Prefix.Length > 0 || string.Equals(reader.Name, "xmlns", StringComparison.Ordinal);
        }
        reader.MoveToElement();
        return has;
    }

    /// <summary>The library would pass over a list, an entry or a marker that stands anywhere else.</summary>
    private bool IsInItsPlace(string name, int depth) =>
        name switch
        {
            "Blobs" or "NextMarker" => depth == 1,
            "Blob" => depth == 2 && _section is Parts.Blobs,
            _ => true,
        };

    private bool IsNew(ref Parts seen, Parts part, int depth)
    {
        _valueDepth = (part & Values) != Parts.None ? depth : null;
        bool isNew = (seen & part) == Parts.None;
        seen |= part;
        return isNew;
    }
}
