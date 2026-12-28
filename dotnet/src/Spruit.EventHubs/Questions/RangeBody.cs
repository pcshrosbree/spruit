using System.Globalization;
using System.Text;
using System.Text.Unicode;
using System.Xml;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Questions;

/// <summary>
/// Reads the body of the hub's answer over HTTPS
/// (<see href="https://learn.microsoft.com/rest/api/eventhub/get-partition-runtime-metadata">Get partition runtime metadata</see>), and
/// checks it by decision 0077, point 7. The bytes come from outside, and nothing in them is trusted.
/// </summary>
internal static class RangeBody
{
    /// <summary>So many bytes a body has at most. A real one has about a thousand.</summary>
    public const int MostBytes = 64 * 1024;

    /// <summary>What the hub gives in place of a number or an offset for a partition that never had an event.</summary>
    private const long NoNumber = -1;
    private const string NoOffset = "-1";

    private const int MillisecondDigits = 3;

    /// <summary>Reads a whole body.</summary>
    /// <param name="body">Its bytes.</param>
    /// <param name="question">What was asked. An answer to something else is not valid.</param>
    /// <returns>The answer, or null if the body is not a valid one.</returns>
    public static RangeAnswer? Read(ReadOnlyMemory<byte> body, RangeQuestion question)
    {
        // UTF-16 can pass for UTF-8, but has zero bytes. And .NET's reader of XML says nothing about half a character at the very end.
        if (body.Length > MostBytes || body.Span.Contains((byte)0) || !Utf8.IsValid(body.Span))
        {
            return null;
        }
        RangeFields fields = new();
        // An answer has no document type. With one, a few bytes could stand for many.
        XmlReaderSettings settings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using MemoryStream bytes = new(body.ToArray(), writable: false);
            using XmlReader reader = XmlReader.Create(bytes, settings);
            while (reader.Read())
            {
                if (!IsAllowed(reader) || !fields.TryTake(reader))
                {
                    return null;
                }
            }
        }
        catch (XmlException)
        {
            return null;
        }
        return IsFor(question, fields) ? AnswerOf(fields) : null;
    }

    /// <summary>
    /// Whether the node is one that an answer can have (ITEM-26). .NET's reader takes other versions of XML too, also some that are none, and an
    /// element with the prefix that XML keeps for namespaces.
    /// </summary>
    private static bool IsAllowed(XmlReader reader)
    {
        if (reader.NodeType is XmlNodeType.XmlDeclaration)
        {
            return string.Equals(reader.GetAttribute("version"), "1.0", StringComparison.Ordinal)
                && IsUtf8(reader.GetAttribute("encoding"));
        }
        return reader.NodeType is not XmlNodeType.Element
            || !string.Equals(reader.Prefix, "xmlns", StringComparison.Ordinal);
    }

    /// <summary>The hub writes UTF-8, and a body need not say so.</summary>
    private static bool IsUtf8(string? encoding) =>
        encoding is null || string.Equals(encoding, "utf-8", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the entry names this hub, group and partition. Its id is an address such as
    /// <c>sb://example.servicebus.windows.net/hub/consumergroups/$Default/partitions/0?timeout=60</c>. It is taken as a text, since parsers of
    /// addresses differ. Scheme and host have to be there and are not compared: with an alias, the host can be another one.
    /// </summary>
    private static bool IsFor(RangeQuestion question, RangeFields fields)
    {
        if (fields.Title is string title && !string.Equals(title, question.Partition, StringComparison.Ordinal))
        {
            return false;
        }
        string address = (fields.Id ?? "").Split('?', 2)[0];
        // The scheme with its colon, nothing, the host, and then the names. They are divided before an escaped slash can become one.
        string[] parts = address.Split('/');
        return parts.Length == 8
            && !address.Contains('#', StringComparison.Ordinal)
            && parts[0].Length > 1
            && parts[0].IndexOf(':', StringComparison.Ordinal) == parts[0].Length - 1
            && parts[1].Length == 0
            && parts[2].Length > 0
            && parts[3].Length > 0
            && IsName(parts[3], question.Hub)
            && string.Equals(parts[4], "consumergroups", StringComparison.Ordinal)
            && parts[5].Length > 0
            && IsName(parts[5], question.ConsumerGroup)
            && string.Equals(parts[6], "partitions", StringComparison.Ordinal)
            && parts[7].Length > 0
            && string.Equals(Decoded(parts[7]), question.Partition, StringComparison.Ordinal);
    }

    /// <summary>Whether a part of the address is this name. A to Z count as a to z, and every other character as it is.</summary>
    private static bool IsName(string part, string name)
    {
        if (Decoded(part) is not string own || own.Length != name.Length)
        {
            return false;
        }
        for (int i = 0; i < own.Length; i++)
        {
            if (SmallOf(own[i]) != SmallOf(name[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The name with its percent-encoding undone once, or null if that isn't UTF-8. <see cref="Uri.UnescapeDataString(string)"/> would leave such
    /// bytes as they are written, and then <c>%FF</c> would pass for a name with these three characters.
    /// </summary>
    private static string? Decoded(string part)
    {
        byte[] written = Encoding.UTF8.GetBytes(part);
        int length = 0;
        for (int i = 0; i < written.Length; i++)
        {
            byte own = written[i];
            // A percent sign that no two digits follow stands for itself.
            if (
                own == '%'
                && i + 2 < written.Length
                && byte.TryParse(
                    written.AsSpan(i + 1, 2),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out byte encoded
                )
            )
            {
                own = encoded;
                i += 2;
            }
            // What is written is never ahead of what is read.
            written[length++] = own;
        }
        Span<byte> bytes = written.AsSpan(0, length);
        return Utf8.IsValid(bytes) ? Encoding.UTF8.GetString(bytes) : null;
    }

    private static char SmallOf(char letter) => char.IsAsciiLetterUpper(letter) ? (char)(letter - 'A' + 'a') : letter;

    /// <summary>The answer, if the four fields fit together. Either all of them stand for "none", or none does.</summary>
    private static RangeAnswer? AnswerOf(RangeFields fields)
    {
        if (
            !TryReadNumber(fields.Oldest, out long oldest)
            || !TryReadNumber(fields.Newest, out long newest)
            || string.IsNullOrEmpty(fields.Offset)
            || TimeOf(fields.Time) is not DateTimeOffset time
        )
        {
            return null;
        }
        bool hasNoOffset = string.Equals(fields.Offset, NoOffset, StringComparison.Ordinal);
        // The hub gives the first moment of the year 1 for a partition that never had an event.
        bool hasNoTime = time == DateTimeOffset.MinValue;
        if (oldest == NoNumber && newest == NoNumber && hasNoOffset && hasNoTime)
        {
            return new RangeAnswer(null);
        }
        return oldest < 0 || oldest > newest || hasNoOffset || hasNoTime
            ? null
            : new RangeAnswer(new PartitionRange(oldest, newest, fields.Offset, time));
    }

    /// <summary>A number has digits alone, or a minus sign before them if it is negative. .NET would take "+5" and "-0" too.</summary>
    private static bool TryReadNumber(string? text, out long number) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)
        && text is not ['+', ..]
        && (number != 0 || text is not ['-', ..]);

    /// <summary>
    /// The time of a text such as <c>2026-12-25T17:45:43.54Z</c>. The hub leaves out zeros at the end. An event's time has whole milliseconds,
    /// so a text with more than that is of no use: a shortened time could be that of no event. <see cref="UtcTime.Parse"/> refuses it: behind the
    /// third digit it takes zeros alone.
    /// </summary>
    private static DateTimeOffset? TimeOf(string? text)
    {
        if (text is not [.., 'Z'])
        {
            return null;
        }
        string whole = text[..^1];
        int point = whole.IndexOf('.', StringComparison.Ordinal);
        string fraction = "";
        if (point >= 0)
        {
            fraction = whole[(point + 1)..].TrimEnd('0');
            if (point == whole.Length - 1)
            {
                return null;
            }
            whole = whole[..point];
        }
        return UtcTime.Parse($"{whole}.{fraction.PadRight(MillisecondDigits, '0')}0000Z");
    }
}
