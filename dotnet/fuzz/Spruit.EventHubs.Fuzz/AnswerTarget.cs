using System.Globalization;
using System.Text;
using System.Xml;
using Shouldly;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Tests.Questions;

namespace Spruit.EventHubs.Fuzz;

/// <summary>
/// Takes an input as steps that write an XML text, and reads that as a hub's answer over HTTPS to the question how far a partition goes.
/// </summary>
/// <remarks>
/// <b>What has to hold:</b> no exception comes out. An answer that is accepted has numbers in order that are not negative, an offset, and a
/// time in whole milliseconds after the first moment of the year 1. An answer written with these values gives the same again, unless it is longer than a body
/// may be. That a partition never had an event is accepted without a further check here; the tests have one for each value.
/// <para>
/// .NET writes the text, so its reader gets sound XML only: only our own code is tested here. A step is one byte. The lower half says which
/// element begins, or that one ends, or that a text or a comment comes. A text's length is in the next byte, and then come its characters. The
/// highest bit puts an element into a namespace that is not its own. The first byte always begins the entry, so only that bit counts in it.
/// </para>
/// </remarks>
internal static class AnswerTarget
{
    private const string Atom = "http://www.w3.org/2005/Atom";
    private const string ServiceBus = "http://schemas.microsoft.com/netservices/2010/10/servicebus/connect";

    private const byte End = 10;
    private const byte Text = 11;
    private const byte Comment = 12;
    private const byte StepBits = 0x0F;
    private const byte OtherNamespace = 0x80;

    /// <summary>The place of each is the step that begins it.</summary>
    private static readonly (string Name, string Space)[] s_elements =
    [
        ("entry", Atom),
        ("id", Atom),
        ("title", Atom),
        ("content", Atom),
        ("PartitionDescription", ServiceBus),
        ("BeginSequenceNumber", ServiceBus),
        ("EndSequenceNumber", ServiceBus),
        ("LastEnqueuedOffset", ServiceBus),
        ("LastEnqueuedTimeUtc", ServiceBus),
        ("other", Atom),
    ];

    /// <summary>
    /// Answers to start from: one with events, one without any, one with a long offset, and one with a comment in a value and things that nobody
    /// knows.
    /// </summary>
    public static byte[][] Seeds { get; } =
    [
        Answer("0", "59", "76304", "2026-12-25T17:45:43.54Z"),
        Answer("-1", "-1", "-1", "0001-01-01T00:00:00Z"),
        Answer("5", "6", new string('a', byte.MaxValue + 1), "2026-12-25T17:45:43Z"),
        [
            .. (byte[])[0, 9, 1, .. Write("7"), End, End, 1, .. Write(RangeText.Id), End, 3, 4, 5, .. Write("5"), End],
            .. (byte[])[6, .. Write("5"), Comment, .. Write("9"), End, 7, .. Write("a"), End],
            .. (byte[])[8, .. Write("2026-12-25T17:45:43Z"), End, End, End, End],
        ],
    ];

    /// <summary>The texts that an answer has.</summary>
    public static byte[][] Words { get; } =
    [
        Encoding.ASCII.GetBytes(RangeText.Id),
        [.. "/consumergroups/"u8],
        [.. "/partitions/"u8],
        [.. "%24Default"u8],
        [.. "0001-01-01T00:00:00Z"u8],
        [.. "2026-12-25T17:45:43.547Z"u8],
        [.. "9223372036854775807"u8],
        [.. "-1"u8],
    ];

    public static void Run(byte[] input)
    {
        if (RangeBody.Read(XmlOf(input), RangeText.Question)?.Range is not PartitionRange range)
        {
            return;
        }
        range.OldestNumber.ShouldBeGreaterThanOrEqualTo(0);
        range.NewestNumber.ShouldBeGreaterThanOrEqualTo(range.OldestNumber);
        range.NewestOffset.ShouldNotBeNullOrEmpty();
        string.Equals(range.NewestOffset, "-1", StringComparison.Ordinal).ShouldBeFalse();
        range.NewestTime.ShouldBeGreaterThan(DateTimeOffset.MinValue);
        (range.NewestTime.Ticks % TimeSpan.TicksPerMillisecond).ShouldBe(0);
        byte[] again = Answer(
            range.OldestNumber.ToString(CultureInfo.InvariantCulture),
            range.NewestNumber.ToString(CultureInfo.InvariantCulture),
            range.NewestOffset,
            range.NewestTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFF'Z'", CultureInfo.InvariantCulture)
        );
        byte[] body = XmlOf(again);
        // The address and the title are there in full now, which can be more than a body may have.
        if (body.Length <= RangeBody.MostBytes)
        {
            RangeBody.Read(body, RangeText.Question).ShouldBe(new RangeAnswer(range));
        }
    }

    private static byte[] Answer(string oldest, string newest, string offset, string time) =>
        [
            .. (byte[])[0, 1, .. Write(RangeText.Id), End, 2, .. Write("0"), End, 3, 4],
            .. (byte[])[5, .. Write(oldest), End, 6, .. Write(newest), End],
            .. (byte[])[7, .. Write(offset), End, 8, .. Write(time), End, End, End, End],
        ];

    /// <summary>The steps that write a text. Its length is one byte in each, so a long one takes more than one.</summary>
    private static byte[] Write(string text) =>
        [
            .. Encoding
                .Latin1.GetBytes(text)
                .Chunk(byte.MaxValue)
                .SelectMany(piece => (byte[])[Text, (byte)piece.Length, .. piece]),
        ];

    /// <summary>The text that the steps write. One that would end an element that is not there, or begin a second root, is passed over.</summary>
    private static byte[] XmlOf(byte[] steps)
    {
        using MemoryStream xml = new();
        XmlWriterSettings settings = new() { Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) };
        using (XmlWriter writer = XmlWriter.Create(xml, settings))
        {
            writer.WriteStartElement(s_elements[0].Name, NamespaceOf(steps.FirstOrDefault()));
            int depth = 1;
            for (int i = 1; i < steps.Length && depth > 0; i++)
            {
                int step = steps[i] & StepBits;
                if (step < s_elements.Length)
                {
                    bool isOther = (steps[i] & OtherNamespace) != 0;
                    writer.WriteStartElement(s_elements[step].Name, isOther ? "other" : s_elements[step].Space);
                    depth++;
                }
                else if (step == End)
                {
                    writer.WriteEndElement();
                    depth--;
                }
                else if (step == Comment)
                {
                    writer.WriteComment("7");
                }
                else if (step == Text && i + 1 < steps.Length)
                {
                    int length = Math.Min(steps[i + 1], steps.Length - i - 2);
                    writer.WriteString(TextOf(steps.AsSpan(i + 2, length)));
                    i += 1 + length;
                }
            }
        }
        return xml.ToArray();
    }

    private static string NamespaceOf(byte first) => (first & OtherNamespace) == 0 ? Atom : "other";

    /// <summary>A character for each byte. XML has none for most of the lowest ones, so a space stands for those.</summary>
    private static string TextOf(ReadOnlySpan<byte> bytes)
    {
        StringBuilder text = new(bytes.Length);
        foreach (byte value in bytes)
        {
            text.Append(XmlConvert.IsXmlChar((char)value) ? (char)value : ' ');
        }
        return text.ToString();
    }
}
