using System.Buffers;

namespace Spruit.Envelopes.Writing;

/// <summary>
/// The form of a content type by RFC 2045, section 5.1, without comments. Outside a quoted value, spaces stand only in a row that touches a
/// semicolon (ENV-8).
/// </summary>
internal static class MediaTypeForm
{
    private static readonly SearchValues<char> s_token = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!#$%&'*+-.^_`{|}~"
    );

    /// <summary>Whether a text is a type and a subtype, and then any number of parameters, each behind a semicolon.</summary>
    internal static bool IsRight(ReadOnlySpan<char> text)
    {
        if (!TryPassToken(ref text) || !TryPass(ref text, '/') || !TryPassToken(ref text))
        {
            return false;
        }
        while (!text.IsEmpty)
        {
            text = text.TrimStart(' ');
            if (!TryPass(ref text, ';'))
            {
                return false;
            }
            text = text.TrimStart(' ');
            if (!TryPassToken(ref text) || !TryPass(ref text, '='))
            {
                return false;
            }
            bool isValue = text.StartsWith('"') ? TryPassQuoted(ref text) : TryPassToken(ref text);
            if (!isValue)
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryPass(ref ReadOnlySpan<char> text, char one)
    {
        if (!text.StartsWith(one))
        {
            return false;
        }
        text = text[1..];
        return true;
    }

    private static bool TryPassToken(ref ReadOnlySpan<char> text)
    {
        int end = text.IndexOfAnyExcept(s_token);
        int length = end < 0 ? text.Length : end;
        text = text[length..];
        return length > 0;
    }

    /// <summary>
    /// Goes past a quoted value: ASCII alone, in which a backslash takes the next character as it is. Control characters are refused before.
    /// </summary>
    private static bool TryPassQuoted(ref ReadOnlySpan<char> text)
    {
        for (int i = 1; i < text.Length; i++)
        {
            if (!char.IsAscii(text[i]))
            {
                return false;
            }
            if (text[i] == '"')
            {
                text = text[(i + 1)..];
                return true;
            }
            if (text[i] == '\\')
            {
                i++;
                if (i < text.Length && !char.IsAscii(text[i]))
                {
                    return false;
                }
            }
        }
        return false;
    }
}
