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

    private static CaptureBlocks Open(byte[] file, CaptureLimits? limits = null) =>
        new(file, CaptureHeader.Read(file, CaptureLimits.Default), limits ?? CaptureLimits.Default);

    /// <summary>Reads all blocks. Adds each one's count and data to <paramref name="found"/>, up to a fault.</summary>
    private static void ReadAll(byte[] file, CaptureLimits? limits = null, List<string>? found = null)
    {
        CaptureBlocks blocks = Open(file, limits);
        while (blocks.TryRead(out CaptureBlock block))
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
        CaptureBlocks blocks = Open(CaptureFile("null", Block(2, s_data), Block(1, s_seven)));
        for (int i = 0; i < 2; i++)
        {
            blocks.TryRead(out CaptureBlock block).ShouldBeTrue();
            block.Data.ToArray().ShouldBe(s_data);
        }
    }

    [Fact]
    public void TryRead_SecondBlock_StartsWhereTheFirstEnds()
    {
        CaptureBlocks blocks = Open(CaptureFile("null", Block(2, s_data), Block(1, s_seven)));
        blocks.TryRead(out CaptureBlock block).ShouldBeTrue();
        block.Offset.ShouldBe(FirstBlock("null"));
        blocks.Pass(block.After);
        blocks.TryRead(out block).ShouldBeTrue();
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
        ShouldRefuse(
            () => ReadAll(file, new() { MaxBlockRecords = 1 }),
            CaptureError.BlockTooManyRecords,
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
        ShouldRefuse(
            () => ReadAll(file, new() { MaxBlockBytes = 11 }),
            CaptureError.BlockTooLarge,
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
        ShouldRefuse(
            () => ReadAll(file, new() { MaxDecompressedBlockBytes = 11 }),
            CaptureError.DecompressedBlockTooLarge,
            FirstBlock("deflate") + 2
        );
    }

    /// <summary>All blocks before it count, not only the last one. They are within the limit, and are given.</summary>
    [Fact]
    public void TryRead_DecompressedFileOverItsLimit_IsRefusedAtThatBlock()
    {
        byte[] packed = Block(2, Deflate(s_data));
        List<string> found = [];
        ShouldRefuse(
            () =>
                ReadAll(CaptureFile("deflate", packed, packed, packed), new() { MaxDecompressedFileBytes = 35 }, found),
            CaptureError.DecompressedFileTooLarge,
            FirstBlock("deflate") + (2 * packed.Length) + 2
        );
        found.ShouldBe(["2: twelve bytes", "2: twelve bytes"]);
    }

    /// <summary>Four bytes that hold eight, an <c>a</c> and a copy of it seven times.</summary>
    private static readonly byte[] s_eightFromFour = [0x4B, 0x84, 0x02, 0x00];

    [Fact]
    public void TryRead_GrowsAsMuchAsTheLimit_IsRead()
    {
        List<string> found = [];
        ReadAll(CaptureFile("deflate", Block(1, s_eightFromFour)), new() { MaxCompressionRatio = 2 }, found);
        found.ShouldBe(["1: aaaaaaaa"]);
    }

    /// <summary>
    /// The limits are for eight bytes that come from four. Each row lowers one of them below the others, or makes two the
    /// same.
    /// </summary>
    [Theory]
    [InlineData(3, 1, 4, nameof(CaptureError.DecompressedBlockTooLarge))]
    [InlineData(5, 1, 5, nameof(CaptureError.CompressionRatioExceeded))]
    [InlineData(4, 1, 3, nameof(CaptureError.DecompressedFileTooLarge))]
    [InlineData(4, 1, 4, nameof(CaptureError.DecompressedBlockTooLarge))]
    [InlineData(5, 1, 4, nameof(CaptureError.CompressionRatioExceeded))]
    [InlineData(7, 2, 7, nameof(CaptureError.DecompressedBlockTooLarge))]
    [InlineData(7, 2, 6, nameof(CaptureError.DecompressedFileTooLarge))]
    public void TryRead_OverSeveralLimitsOnDecompressedBytes_NamesTheSmallest(
        int blockBytes,
        int ratio,
        long fileBytes,
        string error
    )
    {
        CaptureLimits limits = new()
        {
            MaxDecompressedBlockBytes = blockBytes,
            MaxCompressionRatio = ratio,
            MaxDecompressedFileBytes = fileBytes,
        };
        byte[] file = CaptureFile("deflate", Block(1, s_eightFromFour));
        ShouldRefuse(() => ReadAll(file, limits), Enum.Parse<CaptureError>(error), FirstBlock("deflate") + 2);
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

    [Fact]
    public void TryRead_StreamCutShort_IsRefusedAtTheStream()
    {
        byte[] file = CaptureFile("deflate", Block(2, Deflate(s_data)[..4]));
        ShouldRefuse(() => ReadAll(file), CaptureError.DeflateTruncated, FirstBlock("deflate") + 2);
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
