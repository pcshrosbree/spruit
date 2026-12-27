using System.Text;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Single values, lists and maps. The input of each refusal, and of each invalid value, breaks one rule only.</summary>
public sealed class AmqpCursorTests
{
    /// <summary>Reads the one value that <paramref name="input"/> has, after a byte that belongs to something else.</summary>
    private static (AmqpKind Kind, long Bits, string Bytes, uint Count) ReadOnly(byte[] input)
    {
        AmqpCursor cursor = new(input, position: 1);
        AmqpValue value = cursor.Read();
        cursor.AtEnd.ShouldBeTrue();
        value.Position.ShouldBe(1);
        return (value.Kind, value.Bits, Convert.ToHexString(value.Bytes), value.Count);
    }

    private static void Refuse(byte[] input, MessageError error, int position = 0) =>
        ShouldRefuse(() => new AmqpCursor(input).Read(), error, position);

    // Every form that the standard's table of encodings has for a value of a fixed width, part 1, section 1.6.
    [Theory]
    [InlineData("40", "Null", 0)]
    [InlineData("41", "Boolean", 1)]
    [InlineData("42", "Boolean", 0)]
    [InlineData("56 01", "Boolean", 1)]
    [InlineData("56 00", "Boolean", 0)]
    [InlineData("50 FE", "Unsigned", 254)]
    [InlineData("60 FFFE", "Unsigned", 65534)]
    [InlineData("70 FFFFFFFE", "Unsigned", 4294967294)]
    [InlineData("52 FE", "Unsigned", 254)]
    [InlineData("43", "Unsigned", 0)]
    [InlineData("80 FFFFFFFFFFFFFFFE", "ULong", -2)]
    [InlineData("53 FE", "ULong", 254)]
    [InlineData("44", "ULong", 0)]
    [InlineData("51 FE", "Signed", -2)]
    [InlineData("61 FFFE", "Signed", -2)]
    [InlineData("71 FFFFFFFE", "Signed", -2)]
    [InlineData("54 FE", "Signed", -2)]
    [InlineData("81 FFFFFFFFFFFFFFFE", "Long", -2)]
    [InlineData("55 FE", "Long", -2)]
    [InlineData("72 7FC12345", "Float", 0x7FC12345)]
    [InlineData("82 8000000000000000", "Double", long.MinValue)]
    [InlineData("73 0001F600", "Char", 0x1F600)]
    [InlineData("73 0000D800", "Char", 0xD800)]
    [InlineData("73 FFFFFFFF", "Char", 0xFFFFFFFF)]
    [InlineData("83 FFFFFFFFFFFFFFFE", "Timestamp", -2)]
    public void Read_AFixedWidth_GivesItsKindAndBits(string input, string kind, long bits)
    {
        ReadOnly(Hex(input)).ShouldBe((Enum.Parse<AmqpKind>(kind), bits, "", 0u));
    }

    [Theory]
    [InlineData("74 01020304", "Decimal", "01020304")]
    [InlineData("84 0102030405060708", "Decimal", "0102030405060708")]
    [InlineData("94 0102030405060708090A0B0C0D0E0F10", "Decimal", "0102030405060708090A0B0C0D0E0F10")]
    [InlineData("98 0102030405060708090A0B0C0D0E0F10", "Uuid", "0102030405060708090A0B0C0D0E0F10")]
    [InlineData("A0 02 FF00", "Binary", "FF00")]
    [InlineData("A0 00", "Binary", "")]
    [InlineData("B0 00000002 FF00", "Binary", "FF00")]
    [InlineData("A1 02 C3A9", "String", "C3A9")]
    [InlineData("B1 00000002 C3A9", "String", "C3A9")]
    [InlineData("A3 02 6869", "Symbol", "6869")]
    [InlineData("B3 00000002 6869", "Symbol", "6869")]
    [InlineData("E0 03 01 50 01", "Array", "015001")]
    [InlineData("F0 00000006 00000001 50 01", "Array", "000000015001")]
    [InlineData("00 A3 01 78 40", "Described", "00A3017840")]
    public void Read_AValueInBytes_GivesThem(string input, string kind, string bytes)
    {
        ReadOnly(Hex(input)).ShouldBe((Enum.Parse<AmqpKind>(kind), 0L, bytes, 0u));
    }

    [Theory]
    [InlineData("45", "List", "", 0)]
    [InlineData("C0 01 00", "List", "", 0)]
    [InlineData("D0 00000004 00000000", "List", "", 0)]
    [InlineData("C0 03 02 41 42", "List", "4142", 2)]
    [InlineData("D0 00000006 00000002 41 42", "List", "4142", 2)]
    [InlineData("C1 03 02 41 42", "Map", "4142", 2)]
    [InlineData("D1 00000006 00000002 41 42", "Map", "4142", 2)]
    public void Read_AListOrAMap_GivesWhatIsInsideAndTheCount(string input, string kind, string inside, uint count)
    {
        ReadOnly(Hex(input)).ShouldBe((Enum.Parse<AmqpKind>(kind), 0L, inside, count));
    }

    /// <summary>All 256 bytes that a value can begin with. The standard has 39 of them, and one more for a descriptor.</summary>
    [Fact]
    public void Read_AByteThatNamesNoType_IsRefused()
    {
        byte[] known = Hex(
            "00 40 41 42 43 44 45 50 51 52 53 54 55 56 60 61 70 71 72 73 74 80 81 82 83 84 94 98 A0 A1 A3 B0 B1 B3 C0 C1 D0 D1 E0 F0"
        );
        known.Length.ShouldBe(40);
        foreach (byte code in Enumerable.Range(0, 256).Select(i => (byte)i).Except(known))
        {
            Refuse([code, .. new byte[32]], MessageError.UnknownType);
        }
    }

    /// <summary>Its contents are wrong and its end is known, so it says so itself, and the value after it is read.</summary>
    [Theory]
    [InlineData("56 02", "InvalidValue", "")]
    [InlineData("A1 01 FF", "InvalidValue", "FF")]
    [InlineData("B1 00000001 FF", "InvalidValue", "FF")]
    [InlineData("A3 02 C3A9", "InvalidValue", "C3A9")]
    [InlineData("B3 00000002 C3A9", "InvalidValue", "C3A9")]
    [InlineData("C0 02 02 41", "InvalidCount", "41")]
    [InlineData("D0 00000005 00000002 41", "InvalidCount", "41")]
    [InlineData("D0 00000004 FFFFFFFF", "InvalidCount", "")]
    [InlineData("C1 02 01 41", "InvalidCount", "41")]
    [InlineData("C1 02 02 41", "InvalidCount", "41")]
    [InlineData("C0 00", "InvalidCount", "")]
    [InlineData("D1 00000003 000000", "InvalidCount", "")]
    public void Read_AValueWithWrongContents_IsInvalidAndTheNextOneIsRead(string input, string fault, string bytes)
    {
        AmqpCursor cursor = new([.. Hex(input), 0x41], position: 1);
        AmqpValue value = cursor.Read();
        value.Kind.ShouldBe(AmqpKind.Invalid);
        value.Fault.ShouldBe(Enum.Parse<MessageError>(fault));
        value.Position.ShouldBe(1);
        Convert.ToHexString(value.Bytes).ShouldBe(bytes);
        cursor.Read().Kind.ShouldBe(AmqpKind.Boolean);
        cursor.AtEnd.ShouldBeTrue();
    }

    /// <summary>A length of four bytes that would be negative in 32 bits is a large one, and is refused before anything is taken.</summary>
    [Fact]
    public void Read_ALengthBeyondTheInput_IsRefused()
    {
        foreach (string code in new[] { "B0", "B1", "B3", "D0", "D1", "F0" })
        {
            Refuse(Hex($"{code} FFFFFFFF 00"), MessageError.Truncated);
            Refuse(Hex($"{code} 7FFFFFFF 00"), MessageError.Truncated);
        }
    }

    /// <summary>One of each form. Without its last byte, or any more, each is cut short, and never read as something else.</summary>
    [Fact]
    public void Read_AValueCutAnywhere_IsRefusedAtItsStart()
    {
        string[] values =
        [
            "56 01",
            "50 01",
            "51 01",
            "52 01",
            "53 01",
            "54 01",
            "55 01",
            "60 0001",
            "61 0001",
            "70 00000001",
            "71 00000001",
            "72 00000001",
            "73 00000001",
            "74 00000001",
            "80 0000000000000001",
            "81 0000000000000001",
            "82 0000000000000001",
            "83 0000000000000001",
            "84 0000000000000001",
            "94 00000000000000000000000000000001",
            "98 00000000000000000000000000000001",
            "A0 02 0102",
            "A1 02 6162",
            "A3 02 6162",
            "B0 00000002 0102",
            "B1 00000002 6162",
            "B3 00000002 6162",
            "C0 03 02 41 42",
            "C1 03 02 41 42",
            "D0 00000006 00000002 41 42",
            "D1 00000006 00000002 41 42",
            "E0 03 01 50 01",
            "F0 00000006 00000001 50 01",
        ];
        foreach (byte[] value in values.Select(Hex))
        {
            for (int length = 0; length < value.Length; length++)
            {
                Refuse(value[..length], MessageError.Truncated);
            }
        }
    }

    [Fact]
    public void Read_ADescribedValue_EndsWhereItsValueEnds()
    {
        // Its descriptor is a described value too, and so is what it describes.
        byte[] nested = Hex("00  00 53 01 A1 01 61  00 53 02 C0 03 02 41 42");
        AmqpCursor cursor = new([.. nested, 0x41]);
        cursor.Read().Bytes.ToArray().ShouldBe(nested);
        cursor.Read().Bits.ShouldBe(1);
        cursor.AtEnd.ShouldBeTrue();
    }

    [Fact]
    public void TryReadDescriptor_WithNoneNext_ReadsNothing()
    {
        new AmqpCursor([]).TryReadDescriptor().ShouldBeFalse();
        AmqpCursor cursor = new([0x41]);
        cursor.TryReadDescriptor().ShouldBeFalse();
        cursor.Position.ShouldBe(0);
    }

    /// <summary>A message can be 20 MB of descriptors. Reading them must not use the stack, or the process would end.</summary>
    [Fact]
    public void Read_DescriptorsWithoutEnd_AreRefused()
    {
        Refuse(new byte[20 * 1024 * 1024], MessageError.Truncated, 20 * 1024 * 1024);
    }

    /// <summary>No event gets a described value (EVENT-9), so what is wrong with its contents makes no difference. Its end does.</summary>
    [Fact]
    public void Read_AFaultInsideADescribedValue_CountsOnlyIfItHidesTheEnd()
    {
        ReadOnly(Hex("00 53 01 A1 01 FF")).Kind.ShouldBe(AmqpKind.Described);
        ReadOnly(Hex("00 53 01 C1 02 01 41")).Kind.ShouldBe(AmqpKind.Described);
        Refuse(Hex("00 53 01 A1 02 61"), MessageError.Truncated, 3);
        Refuse(Hex("00 53 01"), MessageError.Truncated, 3);
        Refuse(Hex("00 53 01 01"), MessageError.UnknownType, 3);
    }

    private static List<(AmqpKind Kind, int Position)> Items(byte[] input)
    {
        AmqpItems items = new(new AmqpCursor(input).Read());
        List<(AmqpKind Kind, int Position)> found = [];
        while (items.TryRead(out AmqpValue value))
        {
            found.Add((value.Kind, value.Position));
        }
        return found;
    }

    /// <summary>A library's map would keep one of the two. The places count from the message's start, whichever form the map has.</summary>
    [Fact]
    public void Items_AMapWithAKeyTwice_GivesBoth()
    {
        byte[][] entries = [Text("a"), [0x41], Text("a"), Null];
        AmqpKind[] kinds = [AmqpKind.String, AmqpKind.Boolean, AmqpKind.String, AmqpKind.Null];
        Items(Map(entries)).ShouldBe(kinds.Zip([3, 6, 7, 10]));
        Items(LongMap(entries)).ShouldBe(kinds.Zip([9, 12, 13, 16]));
        Items(List(entries)).ShouldBe(kinds.Zip([3, 6, 7, 10]));
        Items(LongList(entries)).ShouldBe(kinds.Zip([9, 12, 13, 16]));
    }

    [Fact]
    public void Items_AnEmptyList_GivesNone()
    {
        Items([0x45]).ShouldBeEmpty();
        Items(List()).ShouldBeEmpty();
    }

    [Fact]
    public void Items_BytesAfterTheLastValue_AreRefused()
    {
        ShouldRefuse(() => Items(Hex("C0 03 01 41 42")), MessageError.BytesLeftOver, 4);
    }

    /// <summary>The value would fit into the message, but not into the list that it is in.</summary>
    [Fact]
    public void Items_AValueThatRunsOutOfItsList_IsRefused()
    {
        byte[] input = [.. Hex("C0 04 01 A1 05 61"), .. "bcdef"u8];
        ShouldRefuse(
            () =>
            {
                AmqpCursor cursor = new(input);
                AmqpItems items = new(cursor.Read());
                items.TryRead(out _);
            },
            MessageError.Truncated,
            3
        );
    }

    /// <summary>The value's bytes are the input's own memory, not a copy, and are where the value says.</summary>
    private static void ShouldBeSliceOf(byte[] input, in AmqpValue value)
    {
        if (!value.Bytes.IsEmpty)
        {
            // Two spans are equal if they are the same memory, whatever is in it.
            ReadOnlySpan<byte> expected = input.AsSpan(value.BytesPosition, value.Bytes.Length);
            (expected == value.Bytes).ShouldBeTrue();
        }
    }

    /// <summary>Whatever the bytes are, they are read or refused, and a value never has bytes from outside the input.</summary>
    /// <remarks>
    /// <para><b>What this proves:</b> no input leads to another exception, or to a loop that does not end.</para>
    /// <para>
    /// <b>Why random inputs matter:</b> the lengths and counts of nested values can contradict each other in more ways than a person
    /// thinks of.
    /// </para>
    /// <para><b>Parameters:</b> <c>input</c>: up to 40 bytes, most of them ones that begin a value or are small lengths.</para>
    /// </remarks>
    [Fact]
    public void Read_AnyBytes_AreReadOrRefused()
    {
        byte[] first = Hex("00 40 41 45 53 56 A0 A1 A3 B0 C0 C1 D0 D1 E0 F0 01 02 03 04 05");
        Gen<byte> likely = Gen.Int[0, first.Length - 1].Select(i => first[i]);
        Gen.Frequency((9, likely), (1, Gen.Byte))
            .Array[0, 40]
            .Sample(input =>
            {
                try
                {
                    AmqpCursor cursor = new(input);
                    while (!cursor.AtEnd)
                    {
                        int before = cursor.Position;
                        AmqpValue value = cursor.Read();
                        cursor.Position.ShouldBeGreaterThan(before);
                        ShouldBeSliceOf(input, value);
                        if (value.Kind is AmqpKind.List or AmqpKind.Map)
                        {
                            AmqpItems items = new(value);
                            uint count = 0;
                            while (items.TryRead(out AmqpValue item))
                            {
                                ShouldBeSliceOf(input, item);
                                count++;
                            }
                            count.ShouldBe(value.Count);
                        }
                    }
                }
                catch (MessageFormatException refused)
                {
                    refused.Position.ShouldBeInRange(0, input.Length);
                }
            });
    }

    /// <summary>What a refusal says can get into a log, so it has nothing of the message.</summary>
    [Fact]
    public void Refusal_OfAValue_HoldsNothingOfIt()
    {
        byte[] secret = Encoding.UTF8.GetBytes("secret");
        byte[] input = [0xA1, 7, .. secret];
        MessageFormatException refused = Should.Throw<MessageFormatException>(() => new AmqpCursor(input).Read());
        refused.ToString().ShouldNotContain("secret");
        refused.Message.ShouldBe("The message is refused at byte 0: a value runs past the end of what it is in.");
    }
}
