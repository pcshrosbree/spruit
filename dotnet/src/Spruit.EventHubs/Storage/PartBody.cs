using System.Globalization;
using System.Runtime.InteropServices;
using Azure;
using Azure.Core;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>A part of a file, as a listing has named the file.</summary>
/// <param name="Entry">The file.</param>
/// <param name="ETag">Its version in the listing, without quotes. It has only characters that an ETag can have.</param>
/// <param name="FileLength">Its whole length in the listing.</param>
/// <param name="From">Where the part begins.</param>
/// <param name="Count">How many bytes it has. At least one, and all inside the file.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct FilePart(EntryAddress Entry, string ETag, long FileLength, long From, int Count);

/// <summary>
/// The answer to one try for a part of a file. It looks at the headers, and reads the bytes to their place. The library does not get them: it would hand them on only later, and
/// could ask for the rest by itself.
/// </summary>
/// <param name="part">What was asked for.</param>
/// <param name="one">The try. It has asked for all that is behind its beginning.</param>
/// <param name="report">Is told how many bytes are in their place.</param>
internal sealed class PartBody(FilePart part, PartProgress.Try one, ITryReport report)
{
    private const int PartialContent = 206;

    /// <summary>So many digits the greatest length has that .NET's client can read. With more, it reads none, whatever they are.</summary>
    private const int MostDigits = 19;

    /// <summary>
    /// With this header, the bytes come in a frame with sums. Spruit never asks for it. If such an answer breaks off, the bytes of the frame could be taken for
    /// the file's.
    /// </summary>
    private const string Frame = "x-ms-structured-body";

    /// <summary>
    /// Whether the header Content-Length can be right. .NET's client takes one that it cannot read as none, and goes on until the connection closes. What the number is
    /// does not matter here: the range says how many bytes there have to be.
    /// </summary>
    public static bool HasPossibleLength(ResponseHeaders headers) =>
        // With it, the other header does not count.
        headers.Contains("Transfer-Encoding")
        || Only(headers, "Content-Length") is not { } length
        || (
            length.Length is > 0 and <= MostDigits
            && !length.AsSpan().ContainsAnyExceptInRange('0', '9')
            && long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out _)
        );

    /// <summary>Takes an answer that says that all went well.</summary>
    /// <param name="response">It. Its body is read only if all headers are right.</param>
    /// <param name="cancellationToken">Gives the request up.</param>
    /// <returns>What is wrong with it. Null if the whole part has come.</returns>
    /// <exception cref="IOException">The answer has broken off.</exception>
    /// <exception cref="OperationCanceledException">The request was given up.</exception>
    /// <exception cref="NotSupportedException">The stream cannot be read.</exception>
    public async Task<AnswerFault?> TakeAsync(Response response, CancellationToken cancellationToken)
    {
        AnswerFault? fault = FaultOf(response.Status, response.Headers);
        if (fault is null && response.ContentStream is { } bytes)
        {
            fault = await ReadAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        return fault;
    }

    /// <summary>
    /// Of what is looked at here, another ETag goes first: then the file has changed, whatever else is wrong (decision 0111, point 3). <see cref="HasPossibleLength"/> was asked before. How many bytes
    /// the header Content-Length names does not count.
    /// </summary>
    private AnswerFault? FaultOf(int status, ResponseHeaders headers)
    {
        string? tag = TagOf(Only(headers, "ETag"));
        if (tag is not null && !string.Equals(tag, part.ETag, StringComparison.Ordinal))
        {
            return AnswerFault.Changed;
        }
        return
            status is PartialContent
            && tag is not null
            && IsTheRange(Only(headers, "Content-Range"))
            && !headers.Contains(Frame)
            ? null
            : AnswerFault.NotWhatWasAsked;
    }

    /// <exception cref="IOException">The answer has broken off.</exception>
    /// <exception cref="OperationCanceledException">The request was given up.</exception>
    /// <exception cref="NotSupportedException">The stream cannot be read.</exception>
    private async Task<AnswerFault?> ReadAsync(Stream bytes, CancellationToken cancellationToken)
    {
        while (one.TryBeginRead(out Memory<byte> into))
        {
            int? count = null;
            PartRead read = PartRead.TooLate;
            try
            {
                count = await bytes.ReadAsync(into, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Each read that has begun has to end here, in whichever way. Otherwise its memory would never be free again.
                if (count is { } came)
                {
                    read = one.EndRead(came);
                }
                else
                {
                    one.ReadFailed();
                }
            }
            switch (read)
            {
                case PartRead.GoOn:
                    report.Holds(one.Tellable);
                    break;
                case PartRead.Whole:
                    return null;
                case PartRead.TooLong:
                    return AnswerFault.NotWhatWasAsked;
                case PartRead.TooShort:
                    throw new IOException("The answer has ended too early.");
                default:
                    // The try is over, so that no further read begins.
                    break;
            }
        }
        throw new OperationCanceledException("The try is over.");
    }

    /// <summary>The value of a header that comes once.</summary>
    /// <returns>Null if there is none, or more than one: nobody knows which one holds.</returns>
    private static string? Only(ResponseHeaders headers, string name)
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

    /// <summary>An ETag without its quotes. HTTP writes it with them, and with nothing before or behind.</summary>
    /// <returns>
    /// Null if it is none. It is one only if it has the characters that a listed one can have. A weak one does not say that the bytes are the same, and a proxy can make
    /// one of a strong one, so it does not show either that the file has changed.
    /// </returns>
    private static string? TagOf(string? header) =>
        header is ['"', .. { Length: > 0 } inside, '"']
        && !inside.Contains('"', StringComparison.Ordinal)
        && !inside.AsSpan().ContainsAnyExceptInRange('!', '~')
            ? inside
            : null;

    /// <summary>Whether a header Content-Range names all that was asked for. It may leave the length of the whole file open, with a star.</summary>
    private bool IsTheRange(string? header)
    {
        const string Unit = "bytes ";
        if (header is null || !header.StartsWith(Unit, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        ReadOnlySpan<char> named = header.AsSpan(Unit.Length);
        int hyphen = named.IndexOf('-');
        int slash = named.IndexOf('/');
        return hyphen >= 0
            && slash > hyphen
            && IsNumber(named[..hyphen], part.From + one.From)
            && IsNumber(named[(hyphen + 1)..slash], part.From + part.Count - 1)
            && (named[(slash + 1)..] is "*" || IsNumber(named[(slash + 1)..], part.FileLength));
    }

    /// <summary>Whether this is the number, in digits alone. One that is too large is another one.</summary>
    private static bool IsNumber(ReadOnlySpan<char> text, long number) =>
        !text.ContainsAnyExceptInRange('0', '9')
        && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long read)
        && read == number;
}
