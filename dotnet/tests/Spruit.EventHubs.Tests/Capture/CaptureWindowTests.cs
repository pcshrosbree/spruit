using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;
using static Spruit.EventHubs.Tests.Capture.StoredEvents;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>A file that arrives in pieces: what the decoder asks for, and that the pieces change nothing (CAP-35).</summary>
public sealed class CaptureWindowTests
{
    /// <summary>Small enough for a test to go over each of them.</summary>
    private static readonly CaptureLimits s_small = new()
    {
        MaxMetadataEntries = 3,
        MaxMetadataEntryBytes = 40,
        MaxBlockRecords = 4,
        MaxBlockBytes = 250,
    };

    private static readonly byte[] s_schema = Entry(SchemaKey, "{}");
    private static readonly byte[] s_codec = Entry(CodecKey, "null");

    /// <summary>A number of more than 64 bits.</summary>
    private static readonly byte[] s_tooLarge = [.. Enumerable.Repeat(More, 9), 2];

    /// <summary>More than enough bytes to go on with, none of which may be asked for.</summary>
    private static readonly byte[] s_more = [.. Enumerable.Repeat((byte)2, 300)];

    private static UInt128 Sync => BinaryPrimitives.ReadUInt128LittleEndian(Encoding.ASCII.GetBytes(Marker));

    /// <summary>
    /// In each file, the last byte of <c>Input</c> is the first one that shows the fault. More bytes follow it, and the
    /// numbers count some of them.
    /// </summary>
    private static readonly (string Name, byte[] Input)[] s_faultsInTheHeader =
    [
        ("other magic bytes", [.. "Obj\u0002"u8]),
        ("a count of too many bits", [.. Magic, .. s_tooLarge]),
        ("a count over the limit", Metadata(4)),
        ("the lowest count", Metadata(long.MinValue)),
        ("a negative size", Metadata(-1, Long(-1))),
        ("a size over the file", Metadata(-1, Long(9999))),
        ("more entries than fit", Metadata(-3, Long(5))),
        ("a negative length", Metadata(1, Long(-1))),
        ("a length over the file", Metadata(1, Long(9999))),
        ("a length over the limit", Metadata(1, Long(41))),
        ("a length over its block", Metadata(-1, Long(3), Sized([1]), Long(1))),
        ("a number that goes on after its block", Metadata(-1, Long(3), Sized([1]), [More])),
        ("a key that is not UTF-8", Metadata(1, Sized([0xFF]))),
        ("a value's length over the limit", Metadata(1, Sized([1]), Long(41))),
        ("two schemas", Metadata(3, s_schema, s_schema)),
        ("two codecs", Metadata(3, s_codec, s_codec)),
        ("a block shorter than its size", Metadata(-1, Long(5), Entry("k", "v"))),
        ("two blocks over the limit", Metadata(2, s_schema, s_codec, Long(2))),
        ("no schema", Metadata(1, s_codec, [End])),
        ("no metadata", Metadata(0)),
        ("a schema that is not UTF-8", Metadata(1, Entry(SchemaKey, [0xFF]), [End])),
        ("an unknown codec", Metadata(2, s_schema, Entry(CodecKey, "snappy"), [End])),
    ];

    /// <summary>A header up to the count of its first map block, then the rest.</summary>
    private static byte[] Metadata(long entries, params byte[][] rest) =>
        [.. Magic, .. Long(entries), .. rest.SelectMany(part => part)];

    private static byte[] SoundBlock(params long[] numbers) =>
        Block(numbers.Length, [.. numbers.SelectMany(number => Record(Sample(number)))]);

    /// <summary>The events and how the read ended.</summary>
    private static string Read(Pieces source)
    {
        StringBuilder found = new();
        try
        {
            CaptureHeader header = source.ReadHeader(s_small);
            CaptureBlockReader reader = new(header, CaptureSchema.Observed, s_small, new CaptureInflater());
            CaptureBatch batch = new();
            while (source.ReadBlock(reader, batch))
            {
                found.AppendLine(Written(batch.Events));
            }
            return found.Append("the end").ToString();
        }
        catch (CaptureFormatException fault)
        {
            return found.Append(Pieces.Written(fault)).ToString();
        }
    }

    /// <summary>
    /// Checks that a file whose bytes are brought only as they are asked for is refused as the whole file is, and how many
    /// had been brought by then.
    /// </summary>
    private static void ShouldBeRefusedAfter(int needed, byte[] input, string name)
    {
        Pieces source = Pieces.Arriving(input);
        string read = Read(source);
        read.EndsWith("the end", StringComparison.Ordinal).ShouldBeFalse(name);
        read.ShouldBe(Read(Pieces.Whole(input)), name);
        source.Brought.ShouldBe(needed, name);
    }

    [Fact]
    public void Next_AFaultInTheHeader_AsksForNothingAfterIt()
    {
        foreach ((string name, byte[] input) in s_faultsInTheHeader)
        {
            ShouldBeRefusedAfter(input.Length, [.. input, .. s_more], name);
        }
    }

    /// <summary>The number itself shows no fault: the file is too short for what it announces.</summary>
    [Fact]
    public void Next_ANumberThatTheFileIsTooShortFor_AsksForNothingAfterIt()
    {
        foreach (
            (string name, byte[] input) in new[]
            {
                ("more entries than the file has room for", Metadata(3)),
                ("a key", Metadata(1, Long(5))),
                ("a block's size", Metadata(-1, Long(5))),
            }
        )
        {
            ShouldBeRefusedAfter(input.Length, [.. input, 2, 2, 2, 2], name);
        }
    }

    [Fact]
    public void Needs_AFaultInABlocksTwoNumbers_AsksForNothingAfterIt()
    {
        foreach (
            (string name, byte[] framing) in new (string, byte[])[]
            {
                ("a count of too many bits", s_tooLarge),
                ("a negative count", Long(-1)),
                ("a count over the limit", Long(5)),
                ("a size of too many bits", [.. Long(1), .. s_tooLarge]),
                ("a negative size", [.. Long(1), .. Long(-1)]),
                ("a size over the file", [.. Long(1), .. Long(9999)]),
                ("a size over the limit", [.. Long(1), .. Long(251)]),
            }
        )
        {
            byte[] input = [.. CaptureFile("null", SoundBlock(1)), .. framing];
            ShouldBeRefusedAfter(input.Length, [.. input, .. s_more], name);
        }
    }

    /// <summary>The limits would let the size through, and the file has one byte too few for it.</summary>
    [Fact]
    public void Needs_ASizeThatTheFileIsTooShortFor_AsksForNothingAfterIt()
    {
        byte[] input = [.. CaptureFile("null", SoundBlock(1)), .. Long(1), .. Long(5)];
        ShouldBeRefusedAfter(input.Length, [.. input, 2, 2, 2, 2], "a size of 5 with 4 bytes left");
    }

    /// <summary>The marker shows it, and nothing behind it is needed for that.</summary>
    [Fact]
    public void Needs_AWrongMarker_AsksForNothingAfterIt()
    {
        byte[] input = CaptureFile("null", SoundBlock(1));
        input[^1] ^= 1;
        ShouldBeRefusedAfter(input.Length, [.. input, .. s_more], "a wrong marker");
    }

    /// <summary>The end of the file is the fault, so all of it is asked for, and no more.</summary>
    [Fact]
    public void Needs_AFileThatIsCutShort_AsksForAllOfIt()
    {
        byte[] whole = CaptureFile("null", SoundBlock(1));
        int header = CaptureFile("null").Length;
        foreach (int end in new[] { 0, 3, 4, header - 1, header, whole.Length - 1 })
        {
            ShouldBeRefusedAfter(end, whole[..end], $"cut at {end}");
        }
    }

    /// <summary>
    /// What is asked for ends with an item, or with the byte that shows whether a number goes on. So a header makes a source
    /// bring, and hold, one item more than has been read, and not what its counts and lengths add up to.
    /// </summary>
    [Fact]
    public void Next_ASoundHeader_AsksItemByItem()
    {
        byte[] input = Header(Entry("key", new byte[40]), s_schema);
        CaptureHeaderNeeds needs = new(s_small);
        List<long> asked = [];
        int there = 0;
        while (needs.Next(new CaptureWindow(input.AsMemory(0, there), 0, input.Length)) is long end)
        {
            end.ShouldBeGreaterThan(there);
            asked.Add(end - there);
            there = (int)end;
        }
        // The magic bytes and the count; two entries, each a length and its bytes twice; the map's end and the marker.
        asked.ShouldBe([4, 1, 1, 3, 1, 40, 1, 11, 1, 2, 1, 16]);
        there.ShouldBe(input.Length);
    }

    /// <summary>Its size has two bytes, each asked for alone. The first one says that another follows.</summary>
    [Fact]
    public void Needs_ASoundBlock_AsksForTheNumbersFirst()
    {
        byte[] input = CaptureFile("null", Block(1, new byte[100]));
        CaptureHeader header = Pieces.Whole(input).ReadHeader(s_small);
        CaptureBlocks blocks = new(header, s_small, new CaptureInflater());
        int start = (int)header.End;
        List<long> asked = [];
        int there = start;
        while (blocks.Needs(new CaptureWindow(input.AsMemory(start..there), start, input.Length)) is long end)
        {
            end.ShouldBeGreaterThan(there);
            asked.Add(end - there);
            there = (int)end;
        }
        asked.ShouldBe([1, 1, 1, 116]);
    }

    /// <summary>The map block claims 4 GiB, and its first key is over the limit.</summary>
    [Fact]
    public void Next_AMapBlockThatEndsFarBehindTheWindow_KeepsItsEnd()
    {
        byte[] input = Metadata(-1, Long(1L << 32), Long(41));
        const long Length = 1L << 33;
        const int KeysLength = 10;
        CaptureHeaderNeeds needs = new(s_small);
        needs.Next(new CaptureWindow(input.AsMemory(0, KeysLength), 0, Length)).ShouldBe(KeysLength + 1);
        CaptureWindow window = new(input, 0, Length);
        needs.Next(window).ShouldBeNull();
        ShouldExceed(() => CaptureHeader.Read(window, s_small), CaptureLimitName.MetadataEntryBytes, 40, KeysLength);
    }

    /// <summary>
    /// A file on a disk can be longer than a span. Its places do not fit in 32 bits, and neither does what a block may claim.
    /// </summary>
    [Fact]
    public void TryRead_FarIntoALongFile_KeepsItsPlaces()
    {
        const long Start = 5_000_000_000;
        byte[] first = SoundBlock(1);
        byte[] input = [.. first, .. Long(1), .. Long(3_000_000_000)];
        CaptureWindow window = new(input, Start, 2 * Start);
        CaptureHeader header = new("{}", 0, CaptureCodec.Null, Sync, Start);
        CaptureBlocks blocks = new(header, CaptureLimits.Default, new CaptureInflater());
        blocks.Needs(window).ShouldBeNull();
        blocks.TryRead(window, out CaptureBlock block).ShouldBeTrue();
        block.Offset.ShouldBe(Start);
        blocks.Pass(block.After);
        blocks.Offset.ShouldBe(Start + first.Length);
        blocks.Needs(window).ShouldBeNull();
        // The file is long enough for this size, so it is the limit that refuses it.
        ShouldExceed(
            () => blocks.TryRead(window, out _),
            CaptureLimitName.BlockBytes,
            CaptureLimits.Default.MaxBlockBytes,
            Start + first.Length + 1
        );
    }

    /// <summary>
    /// Whoever drives the decoder has not brought what <see cref="CaptureBlocks.Needs"/> asks for. That is its fault, but it
    /// must not look like a file that is read to its end.
    /// </summary>
    [Fact]
    public void TryRead_AtTheWindowsEnd_IsAtTheEndOnlyIfTheFileIs()
    {
        byte[] input = CaptureFile("null", SoundBlock(1), SoundBlock(2));
        CaptureHeader header = Pieces.Whole(input).ReadHeader(s_small);
        CaptureBlocks blocks = new(header, s_small, new CaptureInflater());
        blocks.TryRead(CaptureWindow.Whole(input), out CaptureBlock block).ShouldBeTrue();
        blocks.Pass(block.After);
        int second = (int)blocks.Offset;
        // One that ends before the block, too.
        blocks.Needs(new(input.AsMemory(0, second - 1), 0, input.Length)).ShouldBe(second + 1);
        CaptureWindow window = new(input.AsMemory(0, second), 0, input.Length);
        blocks.Needs(window).ShouldBe(second + 1);
        Should.Throw<UnreachableException>(() => blocks.TryRead(window, out _));
        blocks.TryRead(CaptureWindow.Whole(input), out block).ShouldBeTrue();
        blocks.Pass(block.After);
        // At the end of the file, nothing is needed, whatever the window has.
        window = new(input.AsMemory(0, input.Length - 1), 0, input.Length);
        blocks.Needs(window).ShouldBeNull();
        blocks.TryRead(window, out _).ShouldBeFalse();
    }

    /// <summary>The block's marker, or the rest of a number, would end after the greatest place that there is.</summary>
    [Theory]
    [InlineData(new byte[] { 0, 0 })]
    [InlineData(new byte[] { 0, More })]
    public void Needs_AtTheEndOfTheLongestFile_IsEnough(byte[] input)
    {
        long start = long.MaxValue - input.Length;
        CaptureWindow window = new(input, start, long.MaxValue);
        CaptureBlocks blocks = new(new("{}", 0, CaptureCodec.Null, Sync, start), s_small, new CaptureInflater());
        blocks.Needs(window).ShouldBeNull();
        Should
            .Throw<CaptureFormatException>(() => blocks.TryRead(window, out _))
            .Error.ShouldBe(CaptureError.Truncated);
    }

    /// <summary>All but the last byte of that file is there: the marker's first one.</summary>
    [Fact]
    public void Needs_BeforeTheEndOfTheLongestFile_AsksForTheRest()
    {
        const long Start = long.MaxValue - 3;
        CaptureBlocks blocks = new(new("{}", 0, CaptureCodec.Null, Sync, Start), s_small, new CaptureInflater());
        blocks.Needs(new CaptureWindow(new byte[2], Start, long.MaxValue)).ShouldBe(long.MaxValue);
    }

    /// <summary>So that the damage of the test below falls on files that are read to their last event.</summary>
    [Fact]
    public void Read_EachFormWithoutDamage_GivesAllEvents()
    {
        foreach ((bool sizedMap, bool packed) in new[] { (false, false), (false, true), (true, false), (true, true) })
        {
            string events = string.Concat(
                Enumerable
                    .Range(1, 3)
                    .Select(n => $"{Written([Sample(2 * n), Sample((2 * n) + 1)])}{Environment.NewLine}")
            );
            Read(Pieces.Arriving(AnyForm(sizedMap, packed, blocks: 3))).ShouldBe($"{events}the end");
        }
    }

    /// <summary>How a file arrives changes nothing.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this checks:</b> for a damaged file, the decoder gives the same events and the same error from a source that
    /// brings only what is asked for, from one that reads ahead, and from one that brings one byte at a time, as from the whole file. The look at the framing, which
    /// says how much is needed, agrees with the parsing: if it stopped too early, the parsing would miss bytes.
    /// </para>
    /// <para>
    /// <b>Why random inputs matter:</b> the two know the same grammar twice. An example shows that they agree on one fault, and
    /// nobody thinks of all combinations.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> <c>sizedMap</c> and <c>packed</c>: the form of the metadata, and the codec. <c>blocks</c>: 0 to 3.
    /// <c>changes</c>: 0 to 2 bytes, set to a value that counts and lengths often have, or to any. Half of them fall into the
    /// header, whose numbers are few among its bytes. <c>cut</c>: where the file ends; in half of the cases it is whole.
    /// <c>ahead</c>: how far the third source reads ahead.
    /// </para>
    /// </remarks>
    [Fact]
    public void Read_ADamagedFileInPieces_GivesWhatTheWholeFileGives()
    {
        const int InHeader = 40;
        Gen<byte> value = Gen.OneOf(Gen.Byte[0, 12], Gen.Const(More), Gen.Const((byte)0xFF), Gen.Byte);
        Gen<(bool, double, byte)> change = Gen.Select(Gen.Bool, Gen.Double[0, 1], value);
        Gen.Select(
                Gen.Select(Gen.Bool, Gen.Bool, Gen.Int[0, 3]),
                change.Array[0, 2],
                Gen.Select(Gen.Bool, Gen.Double[0, 1]),
                Gen.Int[1, 300]
            )
            .Sample(
                (form, changes, cut, ahead) =>
                {
                    byte[] input = AnyForm(form.Item1, form.Item2, form.Item3);
                    foreach ((bool inHeader, double place, byte changed) in changes)
                    {
                        int length = inHeader ? InHeader : input.Length;
                        input[Math.Min((int)(place * length), length - 1)] = changed;
                    }
                    if (cut.Item1)
                    {
                        input = input[..(int)(cut.Item2 * input.Length)];
                    }
                    string whole = Read(Pieces.Whole(input));
                    Read(Pieces.Arriving(input)).ShouldBe(whole);
                    Read(Pieces.Arriving(input, ahead)).ShouldBe(whole);
                    Read(Pieces.ByteByByte(input)).ShouldBe(whole);
                },
                iter: 5000
            );
    }

    /// <summary>With every part that the framing has: one map block, or two of which one gives its size, and either codec.</summary>
    private static byte[] AnyForm(bool sizedMap, bool packed, int blocks)
    {
        byte[] codec = Entry(CodecKey, packed ? "deflate" : "null");
        byte[] metadata = sizedMap
            ? Metadata(-1, Sized(s_schema), Long(1), codec, [End])
            : Metadata(2, s_schema, codec, [End]);
        List<byte> input = [.. metadata, .. Encoding.ASCII.GetBytes(Marker)];
        for (int number = 1; number <= blocks; number++)
        {
            byte[] records = [.. Record(Sample(2 * number)), .. Record(Sample((2 * number) + 1))];
            input.AddRange(Block(2, packed ? Deflate(records) : records));
        }
        return [.. input];
    }
}
