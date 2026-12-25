using System.Text;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>
/// A block's framing and its limits, beside what the shared cases cover. The data here is not made of records.
/// </summary>
public sealed class CaptureBlocksTests
{
    /// <summary>Twelve bytes, room for two records.</summary>
    private static readonly byte[] s_data = [.. "twelve bytes"u8];
    private static readonly byte[] s_seven = [.. "sevenby"u8];
    private static readonly byte[] s_otherMarker = [.. "another-sync-mrk"u8];

    /// <summary>The first three bits say that this is the last block, and of a type that deflate does not have.</summary>
    private static readonly byte[] s_corrupt = [0b111, 0, 0];

    /// <summary>Four bytes that hold eight, an <c>a</c> and a copy of it seven times.</summary>
    private static readonly byte[] s_eightFromFour = [0x4B, 0x84, 0x02, 0x00];

    private static CaptureBlocks Open(byte[] file, CaptureLimits? limits = null) =>
        new(
            CaptureHeader.Read(CaptureWindow.Whole(file), CaptureLimits.Default),
            limits ?? CaptureLimits.Default,
            new CaptureInflater()
        );

    /// <summary>Reads all blocks. Adds each one's count and data to <paramref name="found"/>, up to a fault.</summary>
    private static void ReadAll(byte[] file, CaptureLimits? limits = null, List<string>? found = null)
    {
        CaptureBlocks blocks = Open(file, limits);
        while (blocks.TryRead(CaptureWindow.Whole(file), out CaptureBlock block))
        {
            found?.Add($"{block.Count}: {Encoding.UTF8.GetString(block.Data)}");
            blocks.Pass(block.After);
        }
    }

    private static int FirstBlock(string codec) => CaptureFile(codec).Length;

    [Theory]
    [InlineData("null")]
    [InlineData("deflate")]
    public void TryRead_ThreeBlocks_GivesThemInOrder(string codec)
    {
        byte[] Stored(byte[] data) => string.Equals(codec, "null", StringComparison.Ordinal) ? data : Deflate(data);
        List<string> found = [];
        ReadAll(
            CaptureFile(codec, Block(2, Stored(s_data)), Block(0, Stored([])), Block(1, Stored(s_seven))),
            found: found
        );
        found.ShouldBe(["2: twelve bytes", "0: ", "1: sevenby"]);
    }

    [Fact]
    public void TryRead_BlockThatWasNotPassed_ComesAgain()
    {
        byte[] file = CaptureFile("null", Block(2, s_data), Block(1, s_seven));
        CaptureBlocks blocks = Open(file);
        for (int i = 0; i < 2; i++)
        {
            blocks.TryRead(CaptureWindow.Whole(file), out CaptureBlock block).ShouldBeTrue();
            block.Data.ToArray().ShouldBe(s_data);
        }
    }

    [Fact]
    public void TryRead_SecondBlock_StartsWhereTheFirstEnds()
    {
        byte[] file = CaptureFile("null", Block(2, s_data), Block(1, s_seven));
        CaptureBlocks blocks = Open(file);
        blocks.TryRead(CaptureWindow.Whole(file), out CaptureBlock block).ShouldBeTrue();
        block.Offset.ShouldBe(FirstBlock("null"));
        blocks.Pass(block.After);
        blocks.TryRead(CaptureWindow.Whole(file), out block).ShouldBeTrue();
        block.Offset.ShouldBe(FirstBlock("null") + Block(2, s_data).Length);
    }

    [Fact]
    public void TryRead_AsManyRecordsAsTheLimit_AreRead()
    {
        Should.NotThrow(() => ReadAll(CaptureFile("null", Block(2, s_data)), new() { MaxBlockRecords = 2 }));
    }

    /// <summary>Order: the count is compared with its limit before the block's size is read, which here is negative.</summary>
    [Fact]
    public void TryRead_MoreRecordsThanTheLimitAndABadSize_IsRefusedForTheLimit()
    {
        byte[] file = CaptureFile("null", [.. Long(2), .. Long(-1)]);
        ShouldExceed(
            () => ReadAll(file, new() { MaxBlockRecords = 1 }),
            CaptureLimitName.BlockRecords,
            1,
            FirstBlock("null")
        );
    }

    [Fact]
    public void TryRead_BlockAsLongAsTheLimit_IsRead()
    {
        Should.NotThrow(() => ReadAll(CaptureFile("null", Block(2, s_data)), new() { MaxBlockBytes = 12 }));
    }

    [Fact]
    public void TryRead_BlockOverTheLimit_IsRefusedAtItsSize()
    {
        byte[] file = CaptureFile("null", Block(2, s_data));
        ShouldExceed(
            () => ReadAll(file, new() { MaxBlockBytes = 11 }),
            CaptureLimitName.BlockBytes,
            11,
            FirstBlock("null") + 1
        );
    }

    /// <summary>Order: a size is compared with the bytes that are left before it is compared with its limit.</summary>
    [Fact]
    public void TryRead_SizePastTheEndAndOverTheLimit_IsRefusedForTheEnd()
    {
        byte[] file = CaptureFile("null", [.. Long(2), .. Long(9), 0, 0, 0]);
        ShouldRefuse(
            () => ReadAll(file, new() { MaxBlockBytes = 1 }),
            CaptureError.LengthExceedsInput,
            FirstBlock("null") + 1
        );
    }

    /// <summary>The limits on decompressed bytes are for decompression, and stored data has a limit of its own.</summary>
    [Fact]
    public void TryRead_CodecNull_HasNoLimitOnDecompressedBytes()
    {
        CaptureLimits limits = new() { MaxDecompressedBlockBytes = 1, MaxDecompressedFileBytes = 1 };
        Should.NotThrow(() => ReadAll(CaptureFile("null", Block(2, s_data)), limits));
    }

    [Fact]
    public void TryRead_DecompressedAsLongAsBothLimits_IsRead()
    {
        byte[] packed = Block(2, Deflate(s_data));
        byte[] file = CaptureFile("deflate", packed, packed, packed);
        CaptureLimits limits = new() { MaxDecompressedBlockBytes = 12, MaxDecompressedFileBytes = 36 };
        Should.NotThrow(() => ReadAll(file, limits));
    }

    [Fact]
    public void TryRead_DecompressedBlockOverItsLimit_IsRefused()
    {
        byte[] file = CaptureFile("deflate", Block(2, Deflate(s_data)));
        ShouldExceed(
            () => ReadAll(file, new() { MaxDecompressedBlockBytes = 11 }),
            CaptureLimitName.DecompressedBlockBytes,
            11,
            FirstBlock("deflate") + 2
        );
    }

    /// <summary>All blocks before it count, not only the last one. They are within the limit, and are given.</summary>
    [Fact]
    public void TryRead_DecompressedFileOverItsLimit_IsRefusedAtThatBlock()
    {
        byte[] packed = Block(2, Deflate(s_data));
        List<string> found = [];
        ShouldExceed(
            () =>
                ReadAll(CaptureFile("deflate", packed, packed, packed), new() { MaxDecompressedFileBytes = 35 }, found),
            CaptureLimitName.DecompressedFileBytes,
            35,
            FirstBlock("deflate") + (2 * packed.Length) + 2
        );
        found.ShouldBe(["2: twelve bytes", "2: twelve bytes"]);
    }

    /// <summary>The block holds eight bytes. If the two limits are the same, the block's own names the error.</summary>
    [Theory]
    [InlineData(6, 7, nameof(CaptureLimitName.DecompressedBlockBytes), 6)]
    [InlineData(7, 6, nameof(CaptureLimitName.DecompressedFileBytes), 6)]
    [InlineData(7, 7, nameof(CaptureLimitName.DecompressedBlockBytes), 7)]
    public void TryRead_OverBothLimitsOnDecompressedBytes_NamesTheSmaller(
        int blockBytes,
        long fileBytes,
        string limit,
        long value
    )
    {
        CaptureLimits limits = new() { MaxDecompressedBlockBytes = blockBytes, MaxDecompressedFileBytes = fileBytes };
        byte[] file = CaptureFile("deflate", Block(1, s_eightFromFour));
        ShouldExceed(
            () => ReadAll(file, limits),
            Enum.Parse<CaptureLimitName>(limit),
            value,
            FirstBlock("deflate") + 2
        );
    }

    /// <summary>The first block uses up what the file may hold, and the second one, a sound stream, holds nothing.</summary>
    [Fact]
    public void TryRead_EmptyDeflateBlockWithNothingLeftOfTheFilesLimit_IsRead()
    {
        List<string> found = [];
        byte[] file = CaptureFile("deflate", Block(2, Deflate(s_data)), Block(0, Deflate([])));
        ReadAll(file, new() { MaxDecompressedFileBytes = 12 }, found);
        found.ShouldBe(["2: twelve bytes", "0: "]);
    }

    /// <summary>A header with nothing after it.</summary>
    [Fact]
    public void TryRead_NoBlock_IsRefusedWhereTheFirstOneWouldStart()
    {
        ShouldRefuse(() => ReadAll(CaptureFile("null")), CaptureError.Truncated, FirstBlock("null"));
    }

    /// <summary>A sound block, and then the start of a number.</summary>
    [Fact]
    public void TryRead_LaterBlockCutInItsCount_IsRefusedAtThatBlock()
    {
        byte[] file = CaptureFile("null", Block(2, s_data), [More]);
        ShouldRefuse(() => ReadAll(file), CaptureError.Truncated, FirstBlock("null") + 30);
    }

    [Fact]
    public void TryRead_NegativeSize_IsRefusedAtTheSize()
    {
        byte[] file = CaptureFile("null", [.. Long(2), .. Long(-1)]);
        ShouldRefuse(() => ReadAll(file), CaptureError.NegativeLength, FirstBlock("null") + 1);
    }

    [Fact]
    public void TryRead_AsManyRecordsAsFit_AreAccepted()
    {
        Should.NotThrow(() => ReadAll(CaptureFile("null", Block(2, new byte[17]))));
    }

    /// <summary>Seventeen bytes hold two whole pieces of six, not three.</summary>
    [Fact]
    public void TryRead_MoreRecordsThanFit_AreRefused()
    {
        byte[] file = CaptureFile("null", Block(3, new byte[17]));
        ShouldRefuse(() => ReadAll(file), CaptureError.BlockCountExceedsData, FirstBlock("null"));
    }

    [Fact]
    public void TryRead_NegativeCount_IsRefusedAtTheBlock()
    {
        byte[] file = CaptureFile("null", Long(-2));
        ShouldRefuse(() => ReadAll(file), CaptureError.NegativeBlockCount, FirstBlock("null"));
    }

    [Fact]
    public void TryRead_AnotherMarker_IsRefusedAtTheMarker()
    {
        byte[] file = CaptureFile("null", [.. Long(2), .. Sized(s_data), .. s_otherMarker]);
        ShouldRefuse(() => ReadAll(file), CaptureError.BadSyncMarker, FirstBlock("null") + 14);
    }

    [Fact]
    public void TryRead_MarkerCutShort_IsRefusedAtTheMarker()
    {
        byte[] file = CaptureFile("null", Block(2, s_data));
        ShouldRefuse(() => ReadAll(file[..^1]), CaptureError.Truncated, FirstBlock("null") + 14);
    }

    [Fact]
    public void TryRead_NoRecordsButData_IsRefusedAtTheBlock()
    {
        byte[] file = CaptureFile("null", Block(0, [1]));
        ShouldRefuse(() => ReadAll(file), CaptureError.BlockTrailingBytes, FirstBlock("null"));
    }

    [Fact]
    public void TryRead_CorruptStream_IsRefusedAtTheStream()
    {
        byte[] file = CaptureFile("deflate", Block(2, s_corrupt));
        ShouldRefuse(() => ReadAll(file), CaptureError.DeflateCorrupt, FirstBlock("deflate") + 2);
    }

    /// <summary>Behind a size of two bytes, the stream starts one byte later.</summary>
    [Fact]
    public void TryRead_LongCorruptStream_IsRefusedBehindItsLongerSize()
    {
        const int TwoByteSize = 64; // The smallest one.
        byte[] stored = new byte[TwoByteSize];
        s_corrupt.CopyTo(stored, 0);
        int offset = FirstBlock("deflate") + Long(2).Length + Long(TwoByteSize).Length;
        byte[] file = CaptureFile("deflate", Block(2, stored));
        ShouldRefuse(() => ReadAll(file), CaptureError.DeflateCorrupt, offset);
    }

    [Fact]
    public void TryRead_StreamCutShort_IsRefusedAtTheStream()
    {
        byte[] file = CaptureFile("deflate", Block(2, Deflate(s_data)[..4]));
        ShouldRefuse(() => ReadAll(file), CaptureError.DeflateCorrupt, FirstBlock("deflate") + 2);
    }

    [Fact]
    public void TryRead_BytesAfterTheStream_AreRefusedAtTheStream()
    {
        byte[] file = CaptureFile("deflate", Block(2, [.. Deflate(s_data), 0, 0, 0]));
        ShouldRefuse(() => ReadAll(file), CaptureError.DeflateTrailingData, FirstBlock("deflate") + 2);
    }

    /// <summary>The marker has sixteen bytes. The file differs from a sound one in the first of them, or in the last.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void TryRead_MarkerThatDiffersInOneByte_IsRefusedAtTheMarker(int place)
    {
        byte[] file = CaptureFile("null", Block(2, s_data));
        int marker = FirstBlock("null") + 14;
        file[marker + place] ^= 1;
        ShouldRefuse(() => ReadAll(file), CaptureError.BadSyncMarker, marker);
    }

    /// <summary>Order: the marker is checked before the count is compared with the data.</summary>
    [Fact]
    public void TryRead_AnotherMarkerAndACountThatDoesNotFit_IsRefusedForTheMarker()
    {
        byte[] file = CaptureFile("null", [.. Long(3), .. Sized(s_data), .. s_otherMarker]);
        ShouldRefuse(() => ReadAll(file), CaptureError.BadSyncMarker, FirstBlock("null") + 14);
    }

    /// <summary>Order: the marker is checked before the data is decompressed.</summary>
    [Fact]
    public void TryRead_AnotherMarkerAndACorruptStream_IsRefusedForTheMarker()
    {
        byte[] file = CaptureFile("deflate", [.. Long(2), .. Sized(s_corrupt), .. s_otherMarker]);
        ShouldRefuse(() => ReadAll(file), CaptureError.BadSyncMarker, FirstBlock("deflate") + 5);
    }
}
