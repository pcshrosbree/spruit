using System.Xml;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// Reads the answer to a listing and looks at how it is built, before the library makes objects of it. The library reads any XML, however
/// many parts it has, and copies its text out of entities.
/// </summary>
internal static class ListingBody
{
    /// <summary>So many entries a page has at most.</summary>
    public const int MostEntries = 1_000;

    /// <summary>
    /// So many bytes a whole page has at most. That is eight kilobytes for each entry of a full one. A sound page can have more, if a thousand
    /// names of nearly 1,024 characters are all such that XML cannot write them: storage then writes nine bytes for each character. Such a
    /// page is refused. No Capture file has such a name. Rust has the same bound, and both change together.
    /// </summary>
    public const int MostBytes = MostEntries * 8 * 1024;

    /// <summary>
    /// So many parts a page has at most: beginnings and ends of elements, attributes, texts and all else that the library makes an object of.
    /// An entry has about a hundred.
    /// </summary>
    public const int MostParts = MostEntries * 300;

    /// <summary>
    /// So many bytes there are at most from one <c>&lt;</c> to the next. The reader of XML collects all attributes of a tag before anybody can
    /// count them, and that sign stands in none.
    /// </summary>
    public const int MostTagBytes = 64 * 1024;

    private const int PieceSize = 16 * 1024;

    /// <summary>Reads all bytes, but no more than <see cref="MostBytes"/> and a piece.</summary>
    /// <returns>The bytes, from their beginning. Null if there are too many.</returns>
    /// <exception cref="IOException">The answer has broken off.</exception>
    /// <exception cref="OperationCanceledException">The request was given up.</exception>
    /// <exception cref="NotSupportedException">The stream cannot be read.</exception>
    public static async Task<MemoryStream?> ReadAsync(Stream answer, CancellationToken cancellationToken)
    {
        MemoryStream all = new();
        byte[] piece = new byte[PieceSize];
        int read;
        while ((read = await answer.ReadAsync(piece, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (read > MostBytes - all.Length)
            {
                await all.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            await all.WriteAsync(piece.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        all.Position = 0;
        return all;
    }

    /// <summary>Looks through a page without keeping any of it. The stream then stands at its beginning again.</summary>
    /// <returns>What is wrong with it. Null if nothing is.</returns>
    public static AnswerFault? FaultOf(MemoryStream page)
    {
        if (!page.TryGetBuffer(out ArraySegment<byte> bytes) || !HasShortTags(bytes))
        {
            return AnswerFault.NoListing;
        }
        // A listing has no document type. With one, a few bytes could stand for many.
        XmlReaderSettings settings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using XmlReader reader = XmlReader.Create(page, settings);
            ListingShape shape = new();
            int parts = 0;
            while (reader.Read())
            {
                parts += 1 + reader.AttributeCount;
                if (parts > MostParts || shape.Entries > MostEntries)
                {
                    return AnswerFault.TooLarge;
                }
                if (
                    reader.NodeType is XmlNodeType.XmlDeclaration && !IsUtf8(reader.GetAttribute("encoding"))
                    || reader.NodeType is XmlNodeType.Element && !shape.Fits(reader)
                    || reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA && !shape.CanHoldText(reader.Depth)
                )
                {
                    return AnswerFault.NoListing;
                }
            }
            return shape.IsWhole ? null : AnswerFault.NoListing;
        }
        catch (XmlException exception)
        {
            // A lack of memory inside it says nothing about the page.
            return StorageFailure.IsLackOfMemory(exception) ? AnswerFault.NoMemory : AnswerFault.NoListing;
        }
        finally
        {
            page.Position = 0;
        }
    }

    /// <summary>
    /// A listing is written in UTF-8. The look at the bytes in <see cref="HasShortTags"/> holds for that alone, and the readers of XML
    /// follow whatever encoding the page names.
    /// </summary>
    /// <param name="encoding">As the page names it. Null if it names none, which means UTF-8.</param>
    private static bool IsUtf8(string? encoding) =>
        encoding is null || string.Equals(encoding, "utf-8", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether no tag is longer than it may be. A page with a zero byte is refused: UTF-16 needs no name in the page, and in it the byte
    /// that stands for <c>&lt;</c> can be half of another character.
    /// </summary>
    private static bool HasShortTags(ReadOnlySpan<byte> page)
    {
        if (page.Contains((byte)0))
        {
            return false;
        }
        while (!page.IsEmpty)
        {
            int next = page[1..].IndexOf((byte)'<');
            int length = next < 0 ? page.Length : next + 1;
            if (length > MostTagBytes)
            {
                return false;
            }
            page = page[length..];
        }
        return true;
    }
}
