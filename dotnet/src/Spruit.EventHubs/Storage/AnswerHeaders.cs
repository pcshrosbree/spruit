using System.Globalization;
using Azure.Core;

namespace Spruit.EventHubs.Storage;

/// <summary>Reads the headers of an answer by the rules of ITEM-24.</summary>
internal static class AnswerHeaders
{
    /// <summary>The most digits that a length can have.</summary>
    private const int MostDigits = 19;

    /// <summary>The value of a header that comes once.</summary>
    /// <returns>Null if there is none, or more than one: nobody knows which one holds.</returns>
    public static string? Only(ResponseHeaders headers, string name)
    {
        if (!headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            return null;
        }
        string? only = null;
        foreach (string value in values)
        {
            if (only is not null)
            {
                return null;
            }
            only = value;
        }
        return only;
    }

    /// <summary>The number in a header Content-Length.</summary>
    /// <returns>Null if it has none that counts.</returns>
    public static long? LengthOf(string? header) =>
        header is { Length: > 0 and <= MostDigits }
        && !header.AsSpan().ContainsAnyExceptInRange('0', '9')
        && long.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            ? length
            : null;

    /// <summary>An ETag without its quotes. HTTP writes it with them, and with nothing before or behind.</summary>
    /// <returns>
    /// Null if it is none. It is one only if it has the characters that a listed one can have. A weak one does not say that the bytes are the same, and a proxy can make
    /// one of a strong one, so it does not show either that the file has changed.
    /// </returns>
    public static string? TagOf(string? header) =>
        header is ['"', .. { Length: > 0 } inside, '"']
        && !inside.Contains('"', StringComparison.Ordinal)
        && !inside.AsSpan().ContainsAnyExceptInRange('!', '~')
            ? inside
            : null;
}
