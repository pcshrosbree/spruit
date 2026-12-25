using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>Numbers, lengths, text and unions. The input of each refusal breaks one rule only.</summary>
public sealed class AvroCursorTests
{
    private const int Branches = 3;

    /// <summary>Nine bytes that all go on, and what follows them.</summary>
    private static byte[] AfterNineBytes(byte firstNine, params byte[] rest) =>
        [.. Enumerable.Repeat(firstNine, 9), .. rest];

    private static long ReadLong(byte[] input) => new AvroCursor(input).ReadLong("long");

    private static byte[] ReadBytes(byte[] input) => new AvroCursor(input).ReadBytes("bytes").ToArray();

    private static byte[] ReadString(byte[] input) => new AvroCursor(input).ReadString("text").ToArray();

    private static int ReadIndex(byte[] input) => new AvroCursor(input).ReadUnionIndex(Branches, "union");

    /// <summary>Every <c>long</c> is read back as it was written.</summary>
    /// <remarks>
    /// <para><b>What this proves:</b> the reader undoes the encoding, and reads no byte too many.</para>
    /// <para>
    /// <b>Why random inputs matter:</b> a mistake in one group of seven bits shows only for values that use that group,
    /// and hand-picked values use few of them.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> <c>value</c>: any <c>long</c>. <c>shift</c>: 0 to 63 bits, by which it is made smaller, so that
    /// every length of the encoding comes up.
    /// </para>
    /// </remarks>
    [Fact]
    public void ReadLong_AnyValueWritten_IsReadBack()
    {
        Gen.Select(Gen.Long, Gen.Int[0, 63])
            .Sample(
                (value, shift) =>
                {
                    byte[] input = [.. Long(value >> shift), More];
                    AvroCursor cursor = new(input);
                    cursor.ReadLong("long").ShouldBe(value >> shift);
                    cursor.Remaining.ShouldBe(1);
                }
            );
    }

    [Fact]
    public void ReadLong_OneBitInTheTenthByte_IsRead()
    {
        ReadLong(AfterNineBytes(0xFF, 1)).ShouldBe(long.MinValue);
    }

    [Fact]
    public void ReadLong_NothingInTheTenthByte_IsRead()
    {
        ReadLong(AfterNineBytes(More, 0)).ShouldBe(0);
    }

    [Fact]
    public void ReadLong_MoreThanOneBitInTheTenthByte_IsRefused()
    {
        ShouldRefuse(() => ReadLong(AfterNineBytes(0xFF, 2)), CaptureError.VarintOverflow, 0);
    }

    /// <summary>The tenth byte says that an eleventh follows. That is refused at once, whether or not there is one.</summary>
    [Fact]
    public void ReadLong_GoesOnAfterTenBytes_IsRefused()
    {
        ShouldRefuse(() => ReadLong(AfterNineBytes(More, More)), CaptureError.VarintOverflow, 0);
        ShouldRefuse(() => ReadLong(AfterNineBytes(More, More, 0)), CaptureError.VarintOverflow, 0);
    }

    /// <summary>The place of a fault counts from the start of the input, not from the last read.</summary>
    [Fact]
    public void ReadLong_FaultInTheSecondValue_IsPlacedFromTheStart()
    {
        byte[] input = [0, .. AfterNineBytes(0xFF, 2)];
        ShouldRefuse(
            () =>
            {
                AvroCursor cursor = new(input);
                cursor.ReadLong("long");
                cursor.ReadLong("long");
            },
            CaptureError.VarintOverflow,
            1
        );
    }

    [Fact]
    public void ReadLong_MoreBytesThanItNeeds_IsRead()
    {
        ReadLong([0x82, 0x00]).ShouldBe(1);
    }

    [Fact]
    public void ReadLong_CutShort_IsRefusedAtItsStart()
    {
        ShouldRefuse(() => ReadLong([More, More]), CaptureError.Truncated, 0);
    }

    [Fact]
    public void ReadDouble_ASignallingNaN_KeepsItsBits()
    {
        const long Bits = 0x7FF0_0000_0000_0001;
        byte[] input = [0x01, 0, 0, 0, 0, 0, 0xF0, 0x7F];
        BitConverter.DoubleToInt64Bits(new AvroCursor(input).ReadDouble("double")).ShouldBe(Bits);
    }

    [Fact]
    public void ReadDouble_CutShort_IsRefused()
    {
        ShouldRefuse(() => new AvroCursor(new byte[7]).ReadDouble("double"), CaptureError.Truncated, 0);
    }

    /// <summary>The eighth byte is there, but after the end of the narrowed input.</summary>
    [Fact]
    public void ReadDouble_PastTheEndOfANarrowedInput_IsRefused()
    {
        ShouldRefuse(
            () =>
            {
                AvroCursor cursor = new(new byte[8]);
                cursor.Narrow(7);
                cursor.ReadDouble("double");
            },
            CaptureError.Truncated,
            0
        );
    }

    /// <summary>The input is a file of twelve bytes, of which those from place 5 to 9 are there.</summary>
    [Fact]
    public void Narrow_InAPartOfAFile_CountsFromTheFilesStart()
    {
        AvroCursor cursor = new(new CaptureWindow(new byte[4], Start: 5, FileLength: 12), 6);
        (cursor.Position, cursor.Remaining).ShouldBe((6, 6));
        long outer = cursor.Narrow(8);
        (outer, cursor.Remaining).ShouldBe((12, 2));
        cursor.Take(2, "bytes").Length.ShouldBe(2);
        cursor.Widen(outer);
        (cursor.Position, cursor.Remaining).ShouldBe((8, 4));
    }

    [Fact]
    public void Take_NegativeCount_IsRefused()
    {
        ShouldRefuse(() => new AvroCursor(new byte[7]).Take(-1, "bytes"), CaptureError.Truncated, 0);
    }

    [Fact]
    public void ReadBytes_NegativeLength_IsRefused()
    {
        ShouldRefuse(() => ReadBytes(Long(-1)), CaptureError.NegativeLength, 0);
    }

    [Fact]
    public void ReadBytes_UpToTheEnd_IsRead()
    {
        ReadBytes(Sized([1, 2, 3])).ShouldBe([1, 2, 3]);
    }

    /// <summary>The second length would be 0 if it were cut to 32 bits.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(1L << 32)]
    public void ReadBytes_PastTheEnd_IsRefused(long length)
    {
        ShouldRefuse(() => ReadBytes(Long(length)), CaptureError.LengthExceedsInput, 0);
    }

    [Fact]
    public void ReadString_BeyondAscii_IsRead()
    {
        ReadString(Sized([.. "\u00E9"u8])).ShouldBe("\u00E9"u8.ToArray());
    }

    [Fact]
    public void ReadString_NotUtf8_IsRefusedAtItsStart()
    {
        ShouldRefuse(() => ReadString(Sized([(byte)'a', 0xFF])), CaptureError.InvalidUtf8, 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ReadUnionIndex_ABranch_IsRead(int index)
    {
        ReadIndex(Long(index)).ShouldBe(index);
    }

    /// <summary>The last two would be 1 if they were cut to 32 bits.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData((1L << 32) + 1)]
    [InlineData(long.MinValue + 1)]
    public void ReadUnionIndex_NoBranch_IsRefused(long index)
    {
        ShouldRefuse(() => ReadIndex(Long(index)), CaptureError.UnionIndexOutOfRange, 0);
    }
}
