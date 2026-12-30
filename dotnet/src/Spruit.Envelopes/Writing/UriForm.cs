using System.Buffers;

namespace Spruit.Envelopes.Writing;

/// <summary>
/// The forms of RFC 3986. The library's <see cref="Uri"/> takes texts that the RFC doesn't allow, and changes some that it does.
/// </summary>
internal static class UriForm
{
    private const int Ipv6Groups = 8;
    private const int MaxGroupDigits = 4;
    private const int Ipv4Parts = 4;

    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private const string Digits = "0123456789";

    /// <summary>What may stand everywhere: <c>unreserved</c> and <c>sub-delims</c>.</summary>
    private const string Plain = Letters + Digits + "-._~!$&'()*+,;=";

    private static readonly SearchValues<char> s_scheme = SearchValues.Create(Letters + Digits + "+-.");
    private static readonly SearchValues<char> s_plain = SearchValues.Create(Plain);
    private static readonly SearchValues<char> s_user = SearchValues.Create(Plain + ":");
    private static readonly SearchValues<char> s_path = SearchValues.Create(Plain + ":@/");
    private static readonly SearchValues<char> s_query = SearchValues.Create(Plain + ":@/?");

    /// <summary>Whether a text is a URI reference (section 4.1). An empty one is.</summary>
    internal static bool IsReference(ReadOnlySpan<char> text) => TryPassScheme(ref text, out _) && IsRest(text);

    /// <summary>Whether a text is an absolute URI (section 4.3): it has a scheme and no fragment.</summary>
    internal static bool IsAbsolute(ReadOnlySpan<char> text) =>
        !text.Contains('#') && TryPassScheme(ref text, out bool isThere) && isThere && IsRest(text);

    /// <summary>Goes past the scheme and its colon, if there is one.</summary>
    /// <returns>False if a colon stands where only a scheme could be in front of it, and that is none.</returns>
    private static bool TryPassScheme(ref ReadOnlySpan<char> text, out bool isThere)
    {
        int end = text.IndexOfAny(":/?#");
        isThere = end >= 0 && text[end] == ':';
        if (!isThere)
        {
            return true;
        }
        ReadOnlySpan<char> scheme = text[..end];
        text = text[(end + 1)..];
        return !scheme.IsEmpty && char.IsAsciiLetter(scheme[0]) && !scheme.ContainsAnyExcept(s_scheme);
    }

    /// <summary>What follows a scheme, or a whole reference without one: an authority, a path, a query and a fragment.</summary>
    private static bool IsRest(ReadOnlySpan<char> text)
    {
        ReadOnlySpan<char> fragment = CutFrom(ref text, '#');
        ReadOnlySpan<char> query = CutFrom(ref text, '?');
        if (text.StartsWith("//", StringComparison.Ordinal))
        {
            text = text[2..];
            int end = text.IndexOf('/');
            ReadOnlySpan<char> authority = end < 0 ? text : text[..end];
            if (!IsAuthority(authority))
            {
                return false;
            }
            text = text[authority.Length..];
        }
        return IsMadeOf(text, s_path) && IsMadeOf(query, s_query) && IsMadeOf(fragment, s_query);
    }

    /// <summary>Cuts the text at the first such character, and gives what stands behind it.</summary>
    private static ReadOnlySpan<char> CutFrom(ref ReadOnlySpan<char> text, char first)
    {
        int at = text.IndexOf(first);
        if (at < 0)
        {
            return default;
        }
        ReadOnlySpan<char> behind = text[(at + 1)..];
        text = text[..at];
        return behind;
    }

    private static bool IsAuthority(ReadOnlySpan<char> text)
    {
        int user = text.IndexOf('@');
        if (user >= 0)
        {
            if (!IsMadeOf(text[..user], s_user))
            {
                return false;
            }
            text = text[(user + 1)..];
        }
        int hostEnd;
        if (text.StartsWith('['))
        {
            int bracket = text.IndexOf(']');
            if (bracket < 0 || !IsAddress(text[1..bracket]))
            {
                return false;
            }
            hostEnd = bracket + 1;
        }
        else
        {
            int colon = text.IndexOf(':');
            hostEnd = colon < 0 ? text.Length : colon;
            if (!IsMadeOf(text[..hostEnd], s_plain))
            {
                return false;
            }
        }
        ReadOnlySpan<char> port = text[hostEnd..];
        return port.IsEmpty || (port[0] == ':' && !port[1..].ContainsAnyExceptInRange('0', '9'));
    }

    /// <summary>Whether a text has only these characters and whole escapes, such as <c>%C3</c>.</summary>
    private static bool IsMadeOf(ReadOnlySpan<char> text, SearchValues<char> allowed)
    {
        for (int at = text.IndexOfAnyExcept(allowed); at >= 0; at = text.IndexOfAnyExcept(allowed))
        {
            text = text[at..];
            if (text.Length < 3 || text[0] != '%' || !char.IsAsciiHexDigit(text[1]) || !char.IsAsciiHexDigit(text[2]))
            {
                return false;
            }
            text = text[3..];
        }
        return true;
    }

    /// <summary>What may stand in brackets: an address of IPv6, or one of a later version.</summary>
    private static bool IsAddress(ReadOnlySpan<char> text) =>
        !text.IsEmpty && text[0] is 'v' or 'V' ? IsLaterAddress(text[1..]) : IsIpv6(text);

    private static bool IsLaterAddress(ReadOnlySpan<char> text)
    {
        int point = text.IndexOf('.');
        return point > 0
            && point < text.Length - 1
            && AreHexDigits(text[..point])
            && !text[(point + 1)..].ContainsAnyExcept(s_user);
    }

    /// <summary>Eight groups, or fewer with one <c>::</c>, which stands for one group or more.</summary>
    private static bool IsIpv6(ReadOnlySpan<char> text)
    {
        int gap = text.IndexOf("::", StringComparison.Ordinal);
        if (gap < 0)
        {
            return CountGroups(text, mayEndInIpv4: true) == Ipv6Groups;
        }
        ReadOnlySpan<char> before = text[..gap];
        ReadOnlySpan<char> behind = text[(gap + 2)..];
        int first = before.IsEmpty ? 0 : CountGroups(before, mayEndInIpv4: false);
        int last = behind.IsEmpty ? 0 : CountGroups(behind, mayEndInIpv4: true);
        return first >= 0 && last >= 0 && first + last < Ipv6Groups;
    }

    /// <summary>How many groups of 16 bits stand here, with a colon between each two, or -1 if something else does.</summary>
    private static int CountGroups(ReadOnlySpan<char> text, bool mayEndInIpv4)
    {
        int count = 0;
        while (true)
        {
            int colon = text.IndexOf(':');
            ReadOnlySpan<char> group = colon < 0 ? text : text[..colon];
            if (group.Length is > 0 and <= MaxGroupDigits && AreHexDigits(group))
            {
                count++;
            }
            else if (colon < 0 && mayEndInIpv4 && IsIpv4(group))
            {
                return count + 2;
            }
            else
            {
                return -1;
            }
            if (colon < 0)
            {
                return count;
            }
            text = text[(colon + 1)..];
        }
    }

    private static bool IsIpv4(ReadOnlySpan<char> text)
    {
        int parts = 0;
        foreach (Range range in text.Split('.'))
        {
            ReadOnlySpan<char> part = text[range];
            bool isByte =
                part.Length is > 0 and <= 3
                && !part.ContainsAnyExceptInRange('0', '9')
                && (part.Length == 1 || part[0] != '0')
                // Texts of one length stand in the order of their numbers.
                && (part.Length < 3 || part.CompareTo("255", StringComparison.Ordinal) <= 0);
            if (!isByte)
            {
                return false;
            }
            parts++;
        }
        return parts == Ipv4Parts;
    }

    private static bool AreHexDigits(ReadOnlySpan<char> text)
    {
        foreach (char one in text)
        {
            if (!char.IsAsciiHexDigit(one))
            {
                return false;
            }
        }
        return true;
    }
}
