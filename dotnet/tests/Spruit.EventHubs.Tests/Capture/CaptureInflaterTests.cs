using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>Decompression, and its limit.</summary>
public sealed class CaptureInflaterTests
{
    /// <summary>More than the first buffer holds, so that the buffer has to grow twice.</summary>
    private const int LongLength = 200_000;
    private static readonly byte[] s_hello = [.. "hello"u8];

    /// <summary>Bytes that differ from place to place, so that a piece in the wrong place shows.</summary>
    private static readonly byte[] s_long = [.. Enumerable.Range(0, LongLength).Select(index => (byte)(index % 251))];

    /// <summary>The first three bits say that this is the last block, and of a type that deflate does not have.</summary>
    private static readonly byte[] s_corrupt = [0b111];

    private static (InflateResult Result, byte[] Data) Inflate(CaptureInflater inflater, byte[] input, int limit)
    {
        InflateResult result = inflater.Inflate(input, limit, out ReadOnlySpan<byte> data);
        return (result, data.ToArray());
    }

    private static void ShouldGive(CaptureInflater inflater, byte[] input, int limit, byte[] expected)
    {
        (InflateResult result, byte[] data) = Inflate(inflater, input, limit);
        result.ShouldBe(InflateResult.Done);
        data.ShouldBe(expected);
    }

    [Fact]
    public void Inflate_StreamLongerThanTheBuffer_ComesBackWhole()
    {
        ShouldGive(new CaptureInflater(), Deflate(s_long), LongLength, s_long);
    }

    [Fact]
    public void Inflate_StreamAsLongAsTheLimit_ComesBackWhole()
    {
        ShouldGive(new CaptureInflater(), Deflate(s_hello), 5, s_hello);
    }

    [Fact]
    public void Inflate_StreamOverTheLimit_IsRefused()
    {
        Inflate(new CaptureInflater(), Deflate(s_hello), 4).Result.ShouldBe(InflateResult.OverLimit);
    }

    /// <summary>The buffer still has the room that the long stream needed. What comes back shows how far it went.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public void Inflate_AfterALongStream_StopsOneByteOverALowerLimit(int limit)
    {
        CaptureInflater inflater = new();
        ShouldGive(inflater, Deflate(s_long), LongLength, s_long);
        (InflateResult result, byte[] data) = Inflate(inflater, Deflate(s_long), limit);
        result.ShouldBe(InflateResult.OverLimit);
        data.ShouldBe(s_long[..(limit + 1)]);
    }

    /// <summary>Whether bytes follow the end cannot matter once the limit is passed.</summary>
    [Theory]
    [InlineData(4, nameof(InflateResult.OverLimit))]
    [InlineData(5, nameof(InflateResult.TrailingData))]
    public void Inflate_WholeStreamAndMoreBytes_IsOverTheLimitFirst(int limit, string expected)
    {
        byte[] input = [.. Deflate(s_hello), 0, 0, 0];
        Inflate(new CaptureInflater(), input, limit).Result.ShouldBe(Enum.Parse<InflateResult>(expected));
    }

    /// <summary>
    /// One stored byte, and then a block of a type that deflate does not have, or nothing. With a limit of zero, both results
    /// are right (CAP-32).
    /// </summary>
    [Theory]
    [InlineData(new byte[] { 0x00, 0x01, 0x00, 0xFE, 0xFF, 0x41, 0x07, 0x00 })]
    [InlineData(new byte[] { 0x00, 0x01, 0x00, 0xFE, 0xFF, 0x41 })]
    public void Inflate_FaultyStream_IsCorruptUnlessItGoesOverTheLimitToo(byte[] input)
    {
        CaptureInflater inflater = new();
        Inflate(inflater, input, 0).Result.ShouldBeOneOf(InflateResult.OverLimit, InflateResult.Corrupt);
        Inflate(inflater, input, 1).Result.ShouldBe(InflateResult.Corrupt);
        Inflate(inflater, input, 2).Result.ShouldBe(InflateResult.Corrupt);
    }

    /// <summary>What a faulty stream leaves behind must not spoil the next one. The three are corrupt, cut short
    /// and followed by another byte.</summary>
    [Fact]
    public void Inflate_AfterAFaultyStream_ReadsTheNextOne()
    {
        CaptureInflater inflater = new();
        foreach (
            byte[] faulty in (byte[][])
                [
                    [.. s_corrupt, 0, 0],
                    Deflate(s_hello)[..^1],
                    [.. Deflate(s_hello), 0],
                ]
        )
        {
            Inflate(inflater, faulty, 100).Result.ShouldNotBe(InflateResult.Done);
            ShouldGive(inflater, Deflate(s_hello), 100, s_hello);
        }
    }

    [Fact]
    public void Inflate_ShortStreamAfterALongOne_IsOnlyItself()
    {
        CaptureInflater inflater = new();
        ShouldGive(inflater, Deflate(s_long), LongLength, s_long);
        ShouldGive(inflater, Deflate(s_hello), LongLength, s_hello);
    }

    [Fact]
    public void Inflate_StreamCutAnywhere_IsCorrupt()
    {
        byte[] stream = Deflate([.. "hello, hello, hello"u8]);
        for (int length = 0; length < stream.Length; length++)
        {
            Inflate(new CaptureInflater(), stream[..length], 100).Result.ShouldBe(InflateResult.Corrupt, $"{length}");
        }
    }

    /// <summary>One byte is the hardest to notice; the largest is more than is read ahead at once.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(20_000)]
    public void Inflate_BytesAfterTheStream_AreRefused(int extra)
    {
        byte[] input = [.. Deflate(s_hello), .. new byte[extra]];
        Inflate(new CaptureInflater(), input, 100).Result.ShouldBe(InflateResult.TrailingData);
    }

    [Fact]
    public void Inflate_StreamOfNoKnownType_IsCorrupt()
    {
        byte[] input = [.. s_corrupt, 0, 0];
        Inflate(new CaptureInflater(), input, 100).Result.ShouldBe(InflateResult.Corrupt);
    }

    /// <summary>
    /// A literal <c>a</c>, then a copy of three bytes from two bytes back, where there is only one. Some decompressors read
    /// a zero there. One byte back is a sound stream, and the only bit that differs.
    /// </summary>
    [Fact]
    public void Inflate_DistanceBeforeTheStartOfTheData_IsCorrupt()
    {
        CaptureInflater inflater = new();
        Inflate(inflater, [0x4B, 0x04, 0x42, 0x00], 100).Result.ShouldBe(InflateResult.Corrupt);
        ShouldGive(inflater, [0x4B, 0x04, 0x02, 0x00], 100, [.. "aaaa"u8]);
    }

    /// <summary>With a higher limit, the buffer could need to be longer than an array can be.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(2_147_483_591)]
    public void Inflate_LimitOutOfRange_IsRefused(int limit) =>
        Should.Throw<ArgumentOutOfRangeException>(() => Inflate(new CaptureInflater(), Deflate(s_hello), limit));

    [Fact]
    public void Inflate_HighestLimit_ReadsAShortStream()
    {
        (InflateResult result, byte[] data) = Inflate(new CaptureInflater(), Deflate(s_hello), 2_147_483_590);
        result.ShouldBe(InflateResult.Done);
        data.ShouldBe(s_hello);
    }
}
