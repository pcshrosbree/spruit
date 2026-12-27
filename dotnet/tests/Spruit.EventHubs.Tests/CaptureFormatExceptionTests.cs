using System.Globalization;
using System.Reflection;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests;

public sealed class CaptureFormatExceptionTests
{
    /// <summary>Made up.</summary>
    private const string Secret = "MadeUpSecret";

    private static readonly string[] s_pieces =
    [
        @"\\?\",
        "//",
        "/",
        ":",
        "@",
        "?",
        "#",
        "\\",
        "https:",
        "7",
        "a",
        ".",
        "\n",
        "\u0085",
        "\u0661",
    ];

    private static CaptureFormatException Fault() =>
        Should.Throw<CaptureFormatException>(() =>
            CaptureFormatException.Throw(CaptureError.BadSyncMarker, 7, $"The marker is wrong.")
        );

    [Fact]
    public void Message_FileNotKnown_IsTheFaultAlone()
    {
        CaptureFormatException fault = Fault();
        fault.FileName.ShouldBeNull();
        fault.Message.ShouldBe("The marker is wrong.");
    }

    [Fact]
    public void Message_FileAndRecordKnown_NamesBoth()
    {
        CaptureFormatException fault = Fault();
        fault.SetRecord(500, 3);
        fault.SetFile("hub/0/file.avro");
        fault.Message.ShouldBe("hub/0/file.avro: Record 3 of the block at byte 500: The marker is wrong.");
        (fault.Offset, fault.Record, fault.DataOffset).ShouldBe((500, 3, 7));
    }

    /// <summary>The same names as in the Rust tests.</summary>
    [Theory]
    [InlineData("ns/hub/0/2026/12/17/10/21/14.avro", "ns/hub/0/2026/12/17/10/21/14.avro")]
    [InlineData("/data/a file.avro", "/data/a file.avro")]
    [InlineData("file:///data/a.avro", "file:///data/a.avro")]
    [InlineData("file:///C:/a.avro", "file:///C:/a.avro")]
    [InlineData("C:\\a.avro", "C:\\a.avro")]
    [InlineData("//x.test/c/b.avro", "//x.test/c/b.avro")]
    [InlineData("https://x.test/c//b.avro", "https://x.test/c//b.avro")]
    [InlineData("https://x.test/c/b.avro", "https://x.test/c/b.avro")]
    [InlineData("https://x.test:10000/c/b.avro", "https://x.test:10000/c/b.avro")]
    [InlineData("https://x.test:/c/b.avro", "https://x.test:/c/b.avro")]
    [InlineData("https://x.test:9", "https://x.test:9")]
    [InlineData("c/b.avro?sig=MadeUpSecret", "c/b.avro")]
    [InlineData("https://x.test/c/b.avro?sv=1&sig=MadeUpSecret", "https://x.test/c/b.avro")]
    [InlineData("https://x.test/c/b.avro#MadeUpSecret", "https://x.test/c/b.avro")]
    [InlineData("https://x.test/c/b.avro#a?sig=MadeUpSecret", "https://x.test/c/b.avro")]
    [InlineData("https://x.test/c/b.avro?u=me:MadeUpSecret@y", "https://x.test/c/b.avro")]
    [InlineData("https://MadeUpSecret@x.test/c/b.avro", null)]
    [InlineData("https://MadeUpSecret/a@x.test/c/b.avro", null)]
    [InlineData("https://me:MadeUpSecret@x.test/c/b.avro", null)]
    [InlineData("https://me:MadeUpSecret/a@x.test/b.avro", null)]
    [InlineData("https://me:MadeUpSecret\\a@x.test/b.avro", null)]
    [InlineData("https://me:MadeUpSecret#a@x.test/b.avro", null)]
    [InlineData("https://me:MadeUpSecret?a@x.test/b.avro", null)]
    [InlineData("https:///me:MadeUpSecret#a@x.test/b.avro", null)]
    [InlineData("https://x.test//me:MadeUpSecret#a@y.test/b.avro", null)]
    [InlineData("https://me:12MadeUpSecret#a@x.test/b.avro", null)]
    [InlineData("https://me:12:MadeUpSecret#a@x.test/b.avro", null)]
    [InlineData("//me:MadeUpSecret#a@x.test/b.avro", null)]
    [InlineData("me:MadeUpSecret", null)]
    [InlineData("https:MadeUpSecret", null)]
    [InlineData("https://x.test:\u0661/b.avro", null)]
    [InlineData("https://x.test:9/a:MadeUpSecret/b.avro", null)]
    [InlineData("https://[::1]/c/b.avro", null)]
    [InlineData("10:21:14.avro", null)]
    [InlineData("a:1:2/b.avro", null)]
    [InlineData("a@b/c.avro", null)]
    [InlineData("a.avro\nb", null)]
    [InlineData("a\u0085b.avro", null)]
    [InlineData("?sig=MadeUpSecret", null)]
    [InlineData("", null)]
    [InlineData(@"\\?\C:\data\events.avro", @"\\?\C:\data\events.avro")]
    [InlineData(@"\\?\UNC\server\share\a.avro", @"\\?\UNC\server\share\a.avro")]
    [InlineData(@"\\?\C:\a.avro?sig=MadeUpSecret", @"\\?\C:\a.avro")]
    [InlineData(@"\\?\C:\a.avro#MadeUpSecret", @"\\?\C:\a.avro")]
    [InlineData(@"\\?\C:\a.avro?u=me:MadeUpSecret@y", @"\\?\C:\a.avro")]
    [InlineData(@"\\?\", null)]
    [InlineData(@"\\?\?sig=MadeUpSecret", null)]
    [InlineData(@"\\?\C:\a@b.avro", null)]
    [InlineData(@"\\?\me:MadeUpSecret", null)]
    [InlineData("\\\\?\\C:\\a\nb.avro", null)]
    [InlineData(@"\\?\https://x.test/c/b.avro?sig=MadeUpSecret", @"\\?\https://x.test/c/b.avro")]
    [InlineData(@"\\?\https://x.test/c/b.avro#a?sig=MadeUpSecret", @"\\?\https://x.test/c/b.avro")]
    // Once only.
    [InlineData(@"\\?\\\?\C:\a.avro", @"\\?\\\")]
    // No other beginning, and nowhere else.
    [InlineData(@"\\.\C:\a?b", @"\\.\C:\a")]
    [InlineData(@"\\.\", @"\\.\")]
    [InlineData("//?/C:/a", "//")]
    [InlineData(@"\\?C:\a.avro", @"\\")]
    [InlineData(@"c\\?\C:\a.avro", @"c\\")]
    public void SetFile_AnyName_KeepsItWithoutSecrets(string given, string? kept)
    {
        CaptureFormatException fault = Fault();
        fault.SetFile(given);
        fault.FileName.ShouldBe(kept);
        fault.Message.ShouldBe(kept is null ? "The marker is wrong." : $"{kept}: The marker is wrong.");
        fault.ToString().ShouldNotContain(Secret);
    }

    /// <summary>A name that is kept has no sign of a secret.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this proves:</b> it has no <c>?</c>, <c>#</c>, <c>@</c> or control character, only digits follow a colon up to
    /// the next slash, and the rule leaves it as it is. What the rule missed could be a secret. The one exception is the
    /// <c>?</c> in a <c>\\?\</c> that the name begins with.
    /// </para>
    /// <para><b>Why random inputs matter:</b> they join the signs in orders that nobody thought of.</para>
    /// <para><b>Parameters:</b> up to 12 of the signs, and some text that the rule passes over.</para>
    /// </remarks>
    [Fact]
    public void SetFile_AnyText_IsCleanAndStaysSo() =>
        Gen.Int[0, s_pieces.Length - 1]
            .Select(piece => s_pieces[piece])
            .Array[0, 12]
            .Sample(
                pieces =>
                {
                    CaptureFormatException fault = Fault();
                    fault.SetFile(string.Concat(pieces));
                    if (fault.FileName is string kept)
                    {
                        const string Prefix = @"\\?\";
                        string rest = kept.StartsWith(Prefix, StringComparison.Ordinal) ? kept[Prefix.Length..] : kept;
                        rest.ShouldNotBeEmpty();
                        rest.ShouldAllBe(character =>
                            character != '?' && character != '#' && character != '@' && !char.IsControl(character)
                        );
                        rest.Split('/', '\\')
                            .ShouldAllBe(part => part.SkipWhile(c => c != ':').Skip(1).All(char.IsAsciiDigit));
                        CaptureFormatException again = Fault();
                        again.SetFile(kept);
                        again.FileName.ShouldBe(kept);
                    }
                },
                print: pieces => string.Concat(pieces)
            );

    /// <summary>
    /// A program can only catch what it can name, and only Spruit makes these exceptions. A type that is internal or a
    /// constructor that is public shows here, whichever file it is in. The one internal type is named here, because whoever splits
    /// a message has to catch it.
    /// </summary>
    [Fact]
    public void Exceptions_OfTheAssembly_ArePublicAndNotMadeByOthers()
    {
        Type[] exceptions =
        [
            .. typeof(CaptureFormatException).Assembly.GetTypes().Where(type => type.IsAssignableTo(typeof(Exception))),
        ];
        exceptions.ShouldBe(
            [typeof(CaptureFormatException), typeof(TooManyPendingReadsException), typeof(MessageFormatException)],
            ignoreOrder: true
        );
        exceptions.Where(type => !type.IsPublic).ShouldBe([typeof(MessageFormatException)]);
        exceptions
            .SelectMany(type => type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            .ShouldBeEmpty();
    }

    /// <summary>The limits' names and the limits themselves are two lists of the same thing.</summary>
    [Fact]
    public void LimitNames_AndTheLimits_AreTheSame()
    {
        string[] limits =
        [
            .. typeof(CaptureLimits)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(limit => limit.Name["Max".Length..]),
        ];
        Enum.GetNames<CaptureLimitName>().ShouldBe(limits, ignoreOrder: true);
    }

    /// <summary>
    /// Some cultures have another minus sign, and a log is often read elsewhere. Each case has one negative number, in another
    /// part of the text. Not all of them can be negative in a file.
    /// </summary>
    [Theory]
    [InlineData("decoder", "The field at byte 0 has the negative length -5.")]
    [InlineData(
        "event",
        "Record 3 of the block at byte 500: The event with the sequence number -5 has no usable offset."
    )]
    [InlineData("last", "The marker is wrong. The last event before it has the sequence number -5.")]
    [InlineData("limit", "The size at byte 7 goes over the limit BlockBytes of -5.")]
    [InlineData("record", "Record -5 of the block at byte 500: The marker is wrong.")]
    [InlineData("block", "Record 3 of the block at byte -5: The marker is wrong.")]
    public void Message_InACultureWithAnotherMinusSign_IsTheSame(string part, string expected)
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        CultureInfo other = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        other.NumberFormat.NegativeSign = "minus ";
        const long Negative = -5;
        try
        {
            CultureInfo.CurrentCulture = other;
            CaptureFormatException fault = part switch
            {
                "decoder" => Should.Throw<CaptureFormatException>(() =>
                    _ = new AvroCursor(AvroBytes.Long(Negative)).ReadLength("field")
                ),
                "event" => CaptureFormatException.OfEvent(CaptureError.OffsetUnusable, 500, 3, Negative, last: null),
                "limit" => Should.Throw<CaptureFormatException>(() =>
                    CaptureFormatException.ThrowLimit(CaptureLimitName.BlockBytes, Negative, 7, "The size")
                ),
                _ => Fault(),
            };
            if (string.Equals(part, "last", StringComparison.Ordinal))
            {
                fault.SetLast(Negative);
            }
            if (string.Equals(part, "record", StringComparison.Ordinal))
            {
                fault.SetRecord(500, Negative);
            }
            if (string.Equals(part, "block", StringComparison.Ordinal))
            {
                fault.SetRecord(Negative, 3);
            }

            fault.Message.ShouldBe(expected);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
