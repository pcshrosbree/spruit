using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>The blocks of a map. An entry here is a key and a value, both byte strings. The tests of an order break two rules at once,
/// on purpose; the others break one at most.</summary>
public sealed class AvroMapBlocksTests
{
    private const int Rounds = 1000;

    /// <summary>Two blocks of one entry each.</summary>
    private static readonly byte[] s_twoBlocks = [2, 0, 0, 2, 0, 0, End];

    private static List<(string Key, string Value)> ReadMap(byte[] input, long maxEntries = long.MaxValue)
    {
        AvroCursor cursor = new(input);
        AvroMapBlocks blocks = new(CaptureLimitName.MapEntries, maxEntries);
        List<(string, string)> entries = [];
        while (blocks.NextEntry(ref cursor))
        {
            string key = Convert.ToHexString(cursor.ReadBytes("key"));
            entries.Add((key, Convert.ToHexString(cursor.ReadBytes("value"))));
        }
        return entries;
    }

    /// <summary>A map has the same entries however it is cut into blocks.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this proves:</b> the blocks of a map, and whether a block gives its size, change none of its entries, nor
    /// their order.
    /// </para>
    /// <para>
    /// <b>Why random inputs matter:</b> the reader carries state from one block to the next. Random cuts reach the changes
    /// between the two kinds of block that hand-written maps leave out.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> <c>blocks</c>: 0 to 4 blocks, each with or without a size, of 1 to 3 entries, with keys of 0 to 3
    /// bytes and values of 0 to 8.
    /// </para>
    /// </remarks>
    [Fact]
    public void NextEntry_AnyBlocks_GivesTheSameEntries()
    {
        Gen<(byte[], byte[])> entry = Gen.Select(Gen.Byte.Array[0, 3], Gen.Byte.Array[0, 8]);
        Gen.Select(Gen.Bool, entry.Array[1, 3])
            .Array[0, 4]
            .Sample(blocks =>
            {
                List<byte> input = [];
                List<(string, string)> expected = [];
                foreach ((bool withSize, (byte[], byte[])[] entries) in blocks)
                {
                    byte[] bytes = [.. entries.SelectMany(e => (byte[])[.. Sized(e.Item1), .. Sized(e.Item2)])];
                    input.AddRange(
                        withSize
                            ? BlockOfSize(entries.Length, bytes.Length, bytes)
                            : [.. Long(entries.Length), .. bytes]
                    );
                    expected.AddRange(
                        entries.Select(e => (Convert.ToHexString(e.Item1), Convert.ToHexString(e.Item2)))
                    );
                }
                input.Add(End);
                ReadMap([.. input]).ShouldBe(expected);
            });
    }

    /// <summary>Asked again after its end, a map does not read what follows it.</summary>
    [Fact]
    public void NextEntry_AfterTheEnd_StaysAtTheEnd()
    {
        AvroCursor cursor = new([End, .. Long(1), .. Entry("k", "v")]);
        AvroMapBlocks blocks = new(CaptureLimitName.MapEntries, long.MaxValue);
        blocks.NextEntry(ref cursor).ShouldBeFalse();
        blocks.NextEntry(ref cursor).ShouldBeFalse();
        cursor.Position.ShouldBe(1);
    }

    [Fact]
    public void NextEntry_BlockEndsBeforeItsSize_IsRefused()
    {
        byte[] input = [.. BlockOfSize(1, 5, Entry("k", "v")), End, End];
        ShouldRefuse(() => ReadMap(input), CaptureError.MapBlockSizeMismatch, 6);
    }

    /// <summary>The value would fit in the input, but not in its block.</summary>
    [Fact]
    public void NextEntry_EntryReachesPastItsBlocksSize_IsRefused()
    {
        byte[] input = [.. BlockOfSize(1, 7, Entry("k", "value")), End];
        ShouldRefuse(() => ReadMap(input), CaptureError.LengthExceedsInput, 4);
    }

    /// <summary>The value's length goes on in the byte after the block, which the entry must not read.</summary>
    [Fact]
    public void NextEntry_NumberReachesPastItsBlocksSize_IsRefused()
    {
        byte[] input = [.. BlockOfSize(1, 2, [0, More]), End, End];
        ShouldRefuse(() => ReadMap(input), CaptureError.Truncated, 3);
    }

    /// <summary>The block ends where the value's length would start.</summary>
    [Fact]
    public void NextEntry_NumberStartsAtItsBlocksEnd_IsRefused()
    {
        byte[] input = [.. BlockOfSize(1, 2, Sized([.. "k"u8])), End, End];
        ShouldRefuse(() => ReadMap(input), CaptureError.Truncated, 4);
    }

    [Fact]
    public void NextEntry_NegativeBlockSize_IsRefused()
    {
        ShouldRefuse(() => ReadMap(BlockOfSize(1, -1, new byte[9])), CaptureError.NegativeLength, 1);
    }

    [Fact]
    public void NextEntry_BlockSizePastTheEnd_IsRefused()
    {
        ShouldRefuse(() => ReadMap(BlockOfSize(1, 5, Entry("k", "v"))), CaptureError.LengthExceedsInput, 1);
    }

    /// <summary>Two entries of the least size, and one that is a byte short.</summary>
    [Fact]
    public void NextEntry_CountThatTheBytesCannotHold_IsRefused()
    {
        ShouldRefuse(() => ReadMap([.. Long(3), .. new byte[5]]), CaptureError.MapCountExceedsData, 0);
    }

    /// <summary>The third entry would fit in the bytes after the block, but not in its five bytes.</summary>
    [Fact]
    public void NextEntry_CountThatItsBlocksSizeCannotHold_IsRefused()
    {
        ShouldRefuse(() => ReadMap(BlockOfSize(3, 5, new byte[9])), CaptureError.MapCountExceedsData, 0);
    }

    /// <summary>Order: that is found before the block's size, a wrong one here, is read.</summary>
    [Fact]
    public void NextEntry_CountWhoseAbsoluteValueIsNoLong_IsRefused()
    {
        ShouldRefuse(() => ReadMap([.. Long(long.MinValue), .. Long(-1)]), CaptureError.MapCountOverflow, 0);
    }

    [Fact]
    public void NextEntry_AsManyEntriesAsTheLimit_AreRead()
    {
        ReadMap(s_twoBlocks, maxEntries: 2).Count.ShouldBe(2);
    }

    /// <summary>The limit counts the entries of all blocks together.</summary>
    [Fact]
    public void NextEntry_MoreEntriesThanTheLimitInTwoBlocks_IsRefusedAtTheSecond()
    {
        ShouldExceed(() => ReadMap(s_twoBlocks, maxEntries: 1), CaptureLimitName.MapEntries, 1, 3);
    }

    [Fact]
    public void NextEntry_BlockWithASizeOverTheLimit_IsRefused()
    {
        byte[] input = [.. BlockOfSize(2, 4, new byte[4]), End];
        ShouldExceed(() => ReadMap(input, maxEntries: 1), CaptureLimitName.MapEntries, 1, 0);
    }

    /// <summary>The two counts add up to one more than the greatest <c>long</c>, which is the limit.</summary>
    [Fact]
    public void NextEntry_CountsThatAddUpPastALong_AreRefused()
    {
        ShouldExceed(
            () => ReadMap([.. Long(1), 0, 0, .. Long(long.MaxValue)]),
            CaptureLimitName.MapEntries,
            long.MaxValue,
            3
        );
    }

    /// <summary>Order: a block's size is read before its count is compared with the limit.</summary>
    [Fact]
    public void NextEntry_BadBlockSizeAndOverTheLimit_IsRefusedForTheSize()
    {
        byte[] input = BlockOfSize(2, -1, new byte[9]);
        ShouldRefuse(() => ReadMap(input, maxEntries: 1), CaptureError.NegativeLength, 1);
    }

    /// <summary>Order: the limit comes before the check that the bytes can hold the count.</summary>
    [Fact]
    public void NextEntry_OverTheLimitAndPastTheBytes_IsRefusedForTheLimit()
    {
        ShouldExceed(() => ReadMap(Long(2), maxEntries: 1), CaptureLimitName.MapEntries, 1, 0);
    }

    /// <summary>
    /// Every kind of read, in a map with and without sizes, after a warm-up and on this one thread: no byte is
    /// allocated in a thousand rounds.
    /// </summary>
    [Fact]
    public void NextEntry_OnceWarm_AllocatesNothing()
    {
        byte[] entries = [.. Sized("key"u8.ToArray()), .. Long(1), .. Sized("text"u8.ToArray()), .. new byte[8], 0];
        byte[] input = [.. Long(1), .. entries, .. BlockOfSize(1, entries.Length, entries), 0];
        ReadEveryKind(input);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int read = ReadEveryKind(input);
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBe(0);
        read.ShouldBe(2 * Rounds);
    }

    private static int ReadEveryKind(byte[] input)
    {
        int entries = 0;
        for (int round = 0; round < Rounds; round++)
        {
            AvroCursor cursor = new(input);
            AvroMapBlocks blocks = new(CaptureLimitName.MapEntries, 2);
            while (blocks.NextEntry(ref cursor))
            {
                cursor.ReadString("key");
                cursor.ReadUnionIndex(2, "union");
                cursor.ReadBytes("text");
                cursor.ReadDouble("double");
                cursor.ReadLong("long");
                entries++;
            }
        }
        return entries;
    }
}
