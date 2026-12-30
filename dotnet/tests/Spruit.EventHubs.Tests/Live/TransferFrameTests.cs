using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Whether a frame takes its message back. The tenth field says so.</summary>
public sealed class TransferFrameTests
{
    private const string Yes = "41";
    private const string No = "42";
    private const string Null = "40";

    /// <summary>A frame with these fields. Its header can be longer than usual, and what stands there says nothing.</summary>
    internal static byte[] Frame(byte[] fields, int header = 2) =>
        WithItsLength([
            0,
            0,
            0,
            0,
            (byte)header,
            0,
            0,
            0,
            .. Enumerable.Repeat((byte)0x41, (header - 2) * 4),
            .. Section(0x14, fields),
            1,
            2,
            3,
        ]);

    private static byte[] WithItsLength(byte[] frame) => [.. Four(frame.Length), .. frame[4..]];

    /// <summary>The first nine fields. The eighth, the state, has a descriptor of its own and counts as one.</summary>
    internal static byte[][] Nine() =>
        [
            Hex("43"),
            Hex("52 07"),
            Binary(1, 2, 3, 4),
            Hex("43"),
            Hex(Yes),
            Hex(No),
            Hex("50 01"),
            Section(0x24, Hex("45")),
            Hex(No),
        ];

    [Theory]
    [InlineData(Yes, true)]
    [InlineData("56 01", true)]
    [InlineData(No, false)]
    [InlineData("56 00", false)]
    [InlineData(Null, false)]
    [InlineData("52 01", false)] // A number is no mark.
    public void IsAborted_TheTenthField_SaysIt(string mark, bool expected)
    {
        TransferFrame.IsAborted(Frame(List([.. Nine(), Hex(mark)]))).ShouldBe(expected);
        TransferFrame.IsAborted(Frame(LongList([.. Nine(), Hex(mark), Hex(No)]))).ShouldBe(expected);
        TransferFrame.IsAborted(Frame(List([.. Nine(), Hex(mark)]), header: 3)).ShouldBe(expected);
    }

    /// <summary>The fields beside it are of the same type, and say something else.</summary>
    [Fact]
    public void IsAborted_TheFieldsBesideIt_DoNotCount()
    {
        byte[][] fields = [.. Nine()[..^1], Hex(Yes), Hex(No), Hex(Yes)];

        TransferFrame.IsAborted(Frame(List(fields))).ShouldBeFalse();
    }

    /// <summary>The same fields in their long forms.</summary>
    [Theory]
    [InlineData(Yes, true)]
    [InlineData(No, false)]
    public void IsAborted_LongFormsBeforeIt_SaysIt(string mark, bool expected)
    {
        byte[][] fields =
        [
            Hex("70 00000001"),
            Hex("70 00000007"),
            Hex("B0 00000004 01020304"),
            Hex("70 00000000"),
            Hex("56 00"),
            Hex("56 01"),
            Hex(Null),
            Hex(Null),
            Hex("56 00"),
            Hex(mark),
        ];

        TransferFrame.IsAborted(Frame(LongList(fields))).ShouldBe(expected);
    }

    [Fact]
    public void IsAborted_FewerFields_IsNot()
    {
        TransferFrame.IsAborted(Frame(List(Nine()))).ShouldBeFalse();
        TransferFrame.IsAborted(Frame(Hex("45"))).ShouldBeFalse();
    }
}

/// <summary>The look at a frame that is right costs no memory.</summary>
[Collection(MeasuringTests.Name)]
public sealed class TransferFrameMemoryTests
{
    [Fact]
    public void IsAborted_AnyFrame_AllocatesNothing()
    {
        byte[] usual = TransferFrameTests.Frame(List(TransferFrameTests.Nine()[..6]));
        byte[] marked = TransferFrameTests.Frame(List([.. TransferFrameTests.Nine(), Hex("41")]));
        int found = 0;

        long allocated = Allocations.InRounds(rounds: 100, () =>
            found += (TransferFrame.IsAborted(usual) ? 1 : 0) + (TransferFrame.IsAborted(marked) ? 1 : 0)
        );

        allocated.ShouldBe(0);
        found.ShouldBeGreaterThanOrEqualTo(100);
    }
}
