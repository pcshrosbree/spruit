using System.Runtime.InteropServices;
using System.Text;

namespace Spruit.EventHubs;

/// <summary>What an error keeps of a file's name (CAP-33, decision 0112).</summary>
/// <param name="Field">For a program: the whole name. Null if none may be shown, or if it is too long. It is never a part of a long one.</param>
/// <param name="Text">For a person: the name, or how a long one begins and <c>...</c>. Null if none may be shown.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct NameInError(string? Field, string? Text)
{
    /// <summary>In bytes of UTF-8.</summary>
    private const int MostInField = 100_000;

    /// <summary>In bytes of UTF-8. The <c>...</c> does not count.</summary>
    private const int MostInText = 1024;

    /// <summary>Takes out what could be a secret, and then looks at the length of what is left.</summary>
    public static NameInError Of(string name)
    {
        if (CaptureFormatException.LengthWithoutSecrets(name) is not int length)
        {
            return default;
        }
        // Only what the error keeps is copied.
        ReadOnlySpan<char> safe = name.AsSpan(0, length);
        string? field = Fits(safe, MostInField) ? name[..length] : null;
        return new NameInError(field, field is not null && Fits(safe, MostInText) ? field : BeginningOf(safe));
    }

    /// <summary>
    /// Half a surrogate pair counts as three bytes, those of the sign that .NET writes in its place. No character has less than one byte, so
    /// a very long name is not counted.
    /// </summary>
    private static bool Fits(ReadOnlySpan<char> name, int most) =>
        name.Length <= most && Encoding.UTF8.GetByteCount(name) <= most;

    /// <summary>As many whole characters as fit into the text.</summary>
    private static string BeginningOf(ReadOnlySpan<char> name)
    {
        int bytes = 0;
        int end = 0;
        while (end < name.Length)
        {
            // For half a pair, this gives the sign that stands in its place.
            _ = Rune.DecodeFromUtf16(name[end..], out Rune character, out int length);
            bytes += character.Utf8SequenceLength;
            if (bytes > MostInText)
            {
                break;
            }
            end += length;
        }
        return string.Concat(name[..end], "...");
    }
}
