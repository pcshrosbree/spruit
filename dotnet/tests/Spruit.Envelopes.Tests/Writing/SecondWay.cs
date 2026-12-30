using System.Text;
using System.Text.RegularExpressions;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Tests.Writing;

/// <summary>
/// ENV-8 worked out in another way than in the library: the forms as patterns, close to the grammars of the RFCs, and each reason on its own
/// over all texts in their order.
/// </summary>
internal static class SecondWay
{
    private const string Escape = "%[0-9A-Fa-f]{2}";
    private const string Plain = @"A-Za-z0-9\-._~!$&'()*+,;=";
    private const string Char = $"(?:[{Plain}:@]|{Escape})";
    private const string Group = "[0-9A-Fa-f]{1,4}";
    private const string Byte = "(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])";
    private const string Ipv4 = $@"{Byte}(?:\.{Byte}){{3}}";
    private const string Last32 = $"(?:{Group}:{Group}|{Ipv4})";

    /// <summary>The nine lines of <c>IPv6address</c> in RFC 3986, appendix A.</summary>
    private const string Ipv6 =
        $"(?:{Group}:){{6}}{Last32}"
        + $"|::(?:{Group}:){{5}}{Last32}"
        + $"|(?:{Group})?::(?:{Group}:){{4}}{Last32}"
        + $"|(?:(?:{Group}:){{0,1}}{Group})?::(?:{Group}:){{3}}{Last32}"
        + $"|(?:(?:{Group}:){{0,2}}{Group})?::(?:{Group}:){{2}}{Last32}"
        + $"|(?:(?:{Group}:){{0,3}}{Group})?::{Group}:{Last32}"
        + $"|(?:(?:{Group}:){{0,4}}{Group})?::{Last32}"
        + $"|(?:(?:{Group}:){{0,5}}{Group})?::{Group}"
        + $"|(?:(?:{Group}:){{0,6}}{Group})?::";

    private const string Host = $@"(?:\[(?:{Ipv6}|[vV][0-9A-Fa-f]+\.[{Plain}:]+)\]|(?:[{Plain}]|{Escape})*)";
    private const string Authority = $"(?:(?:[{Plain}:]|{Escape})*@)?{Host}(?::[0-9]*)?";
    private const string Rooted = $"//{Authority}(?:/{Char}*)*|/(?:{Char}+(?:/{Char}*)*)?";
    private const string WithScheme = $"[A-Za-z][A-Za-z0-9+.-]*:(?:{Rooted}|{Char}+(?:/{Char}*)*|)";
    private const string Relative = $"(?:{Rooted}|(?:[{Plain}@]|{Escape})+(?:/{Char}*)*|)";
    private const string Query = $"(?:{Char}|[/?])*";

    private const string Token = "[!#$%&'*+.0-9A-Z^_`a-z{|}~-]+";
    private const string Quoted = """
        "(?:[^"\\\r\u0080-\uffff]|\\[\x00-\x7f])*"
        """;

    internal static Regex UriReference { get; } = Whole($@"(?:{WithScheme}|{Relative})(?:\?{Query})?(?:#{Query})?");
    internal static Regex AbsoluteUri { get; } = Whole($@"{WithScheme}(?:\?{Query})?");
    internal static Regex MediaType { get; } = Whole($"{Token}/{Token}(?: *; *{Token}=(?:{Token}|{Quoted}))*");

    /// <summary>The months by how long they are. February has a line for leap years, and one for all others.</summary>
    internal static Regex Time { get; } =
        Whole(
            "(?:[0-9]{4}-(?:(?:0[13578]|1[02])-(?:0[1-9]|[12][0-9]|3[01])|(?:0[469]|11)-(?:0[1-9]|[12][0-9]|30)|02-(?:0[1-9]|1[0-9]|2[0-8]))"
                + "|(?:[0-9]{2}(?:0[48]|[2468][048]|[13579][26])|(?:[02468][048]|[13579][26])00)-02-29)"
                + @"T(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9](?:\.[0-9]+)?(?:Z|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
        );

    private static readonly Regex s_attribute = Whole("[a-z0-9]+");

    private static readonly string[] s_taken =
    [
        "specversion",
        "type",
        "source",
        "id",
        "sequence",
        "partitionkey",
        "data",
        "sequencetype",
        "datacontenttype",
    ];

    /// <summary>The order of ENV-8, as it stands there.</summary>
    private static readonly RefusalReason[] s_order =
    [
        RefusalReason.Empty,
        RefusalReason.ForbiddenCharacter,
        RefusalReason.AboveTheBasicPlane,
        RefusalReason.ReadsAsAnError,
        RefusalReason.WrongFormat,
        RefusalReason.OtherMode,
        RefusalReason.NameNotAllowed,
    ];

    private enum Kind
    {
        Field,
        Attribute,
        Message,
        Property,
    }

    /// <summary>The refusal for names that are all whole.</summary>
    internal static Refusal? Refuse(EnvelopeDetails details, IReadOnlyDictionary<string, object?> ownProperties)
    {
        List<(Kind Kind, string Name, string? Text)> texts =
        [
            (Kind.Field, "type", details.Type),
            (Kind.Field, "source", details.Source),
            (Kind.Field, "id", details.Id),
            (Kind.Field, "partitionkey", details.PartitionKey),
            .. (details.Attributes ?? new Dictionary<string, string>(StringComparer.Ordinal))
                .OrderBy(each => Convert.ToHexString(Encoding.UTF8.GetBytes(each.Key)), StringComparer.Ordinal)
                .Select(each => (Kind.Attribute, each.Key, (string?)each.Value)),
            (Kind.Message, "contentType", details.ContentType),
            .. ownProperties
                .OrderBy(each => Convert.ToHexString(Encoding.UTF8.GetBytes(each.Key)), StringComparer.Ordinal)
                .Select(each => (Kind.Property, each.Key, each.Value as string)),
        ];
        foreach (RefusalReason reason in s_order)
        {
            foreach ((Kind kind, string name, string? text) in texts)
            {
                if (Applies(reason, kind, name, text))
                {
                    return new Refusal(reason, name);
                }
            }
        }
        return null;
    }

    private static bool Applies(RefusalReason reason, Kind kind, string name, string? text) =>
        reason switch
        {
            RefusalReason.Empty => kind is Kind.Field && (text ?? (name is "type" or "source" ? "" : "x")).Length == 0,
            RefusalReason.ForbiddenCharacter => kind is not Kind.Property && CodePoints(text).Any(IsForbidden),
            RefusalReason.AboveTheBasicPlane => kind is not Kind.Property && CodePoints(text).Any(one => one > 0xFFFF),
            RefusalReason.ReadsAsAnError => kind is not Kind.Property
                && text is not null
                && (
                    text.EndsWith(" cannot be converted to an Avro type", StringComparison.Ordinal)
                    || text is "0001-01-01T00:00:00.0000000" or "9999-12-31T23:59:59.9999999"
                ),
            RefusalReason.WrongFormat => text is not null
                && (kind, name) switch
                {
                    (Kind.Field, "source") => !UriReference.IsMatch(text),
                    (Kind.Attribute, "dataschema") => !AbsoluteUri.IsMatch(text),
                    (Kind.Attribute, "time") => !Time.IsMatch(text),
                    (Kind.Attribute, "subject") => text.Length == 0,
                    (Kind.Message, _) => !MediaType.IsMatch(text),
                    _ => false,
                },
            RefusalReason.OtherMode => (kind is Kind.Message || (kind is Kind.Property && name is "content-type"))
                && text is not null
                && !CodePoints(text).Any(one => one is >= 0xD800 and <= 0xDFFF)
                && text.TrimStart(' ', '\t').StartsWith("application/cloudevents", StringComparison.OrdinalIgnoreCase),
            RefusalReason.NameNotAllowed => kind switch
            {
                Kind.Attribute => !s_attribute.IsMatch(name)
                    || s_taken.Contains(name, StringComparer.Ordinal)
                    || name.StartsWith("spruit", StringComparison.Ordinal),
                Kind.Property => name.StartsWith("cloudEvents:", StringComparison.Ordinal)
                    || name.StartsWith("cloudEvents_", StringComparison.Ordinal)
                    || name.StartsWith("ce_", StringComparison.Ordinal),
                _ => false,
            },
            _ => throw new InvalidOperationException($"There is no {reason}."),
        };

    /// <summary>The code points of a text. Half of a surrogate pair stands for itself.</summary>
    private static IEnumerable<int> CodePoints(string? text)
    {
        for (int i = 0; i < (text?.Length ?? 0); i++)
        {
            bool isPair = i + 1 < text!.Length && char.IsSurrogatePair(text[i], text[i + 1]); // The loop runs only if there is a text.
            yield return isPair ? char.ConvertToUtf32(text[i], text[++i]) : text[i];
        }
    }

    private static bool IsForbidden(int one) =>
        one is <= 0x1F or (>= 0x7F and <= 0x9F) or (>= 0xD800 and <= 0xDFFF) or (>= 0xFDD0 and <= 0xFDEF)
        || one % 0x10000 >= 0xFFFE;

    /// <summary>A pattern for a whole text. <c>\z</c> is the end alone, and not also a line feed before it.</summary>
    private static Regex Whole(string pattern) =>
        new(
            $@"\A(?:{pattern})\z",
            RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
            TimeSpan.FromSeconds(10)
        );
}
