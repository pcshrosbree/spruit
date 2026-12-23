using System.Text.Json.Nodes;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;
using static Spruit.EventHubs.Tests.Capture.StoredEvents;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>Whole files: blocks of records, what comes before a fault, and random and damaged files.</summary>
public sealed class CaptureBlockReaderTests
{
    private const int Rounds = 100;

    /// <summary>A little more than was measured, on .NET 10 and 11.</summary>
    private const int MostForADecompressor = 1000;

    private static readonly StoredProperty[] s_two = [StoredEvents.Long("a", 1), StoredEvents.Long("b", 2)];

    /// <summary>
    /// The events of each block, and the fault that ended the reading, if there is one. The last entry of a file with a fault
    /// is what the faulty block gave.
    /// </summary>
    private static (List<string> Blocks, CaptureFormatException? Fault) Read(
        byte[] file,
        CaptureSchema schema = CaptureSchema.Observed,
        CaptureLimits? limits = null
    )
    {
        limits ??= CaptureLimits.Default;
        CaptureBlockReader reader = new(file, CaptureHeader.Read(file, limits), schema, limits);
        CaptureBatch batch = new();
        List<string> blocks = [];
        try
        {
            while (reader.ReadBlock(batch))
            {
                blocks.Add(Written(batch.Events));
            }
            batch.Events.ShouldBeEmpty();
            return (blocks, null);
        }
        catch (CaptureFormatException fault)
        {
            blocks.Add(Written(batch.Events));
            // Asked again, it has to give the same, and never the end of the file.
            CaptureFormatException again = Should.Throw<CaptureFormatException>(() => reader.ReadBlock(batch));
            again.ShouldNotBeSameAs(fault);
            again.Message.ShouldBe(fault.Message);
            (again.Error, again.Offset, again.DataOffset, again.Record).ShouldBe(
                (fault.Error, fault.Offset, fault.DataOffset, fault.Record)
            );
            (again.Limit, again.LimitValue).ShouldBe((fault.Limit, fault.LimitValue));
            Written(batch.Events).ShouldBe(blocks[^1]);
            return (blocks, fault);
        }
    }

    private static byte[] Records(StoredEvent[] events, MapForm form = MapForm.Plain) =>
        [.. events.SelectMany(stored => Record(stored, form))];

    private static byte[] BlockOf(params StoredEvent[] events) => Block(events.Length, Records(events));

    private static int FirstBlock => CaptureFile("null").Length;

    /// <summary>How many events a block gave, from what <see cref="Written"/> made of them.</summary>
    private static int EventsIn(string block) => JsonNode.Parse(block).ShouldNotBeNull().AsArray().Count;

    /// <summary>The place is one in the file. For a fault in a record, that is its block's start.</summary>
    private static void ShouldBeAt(
        CaptureFormatException? fault,
        CaptureError error,
        long offset,
        long? dataOffset = null,
        long? record = null
    )
    {
        fault.ShouldNotBeNull();
        (fault.Error, fault.Offset, fault.DataOffset, fault.Record).ShouldBe((error, offset, dataOffset, record));
        fault.InnerException.ShouldBeNull();
        // Thrown on, and not thrown again: the trace starts where the fault was found.
        fault
            .StackTrace.ShouldNotBeNull()
            .ShouldContain($"{nameof(CaptureFormatException)}.{nameof(CaptureFormatException.Throw)}");
    }

    /// <summary>The reader does not hide a block of no records, since the archive reader has to know the file's layout.</summary>
    [Fact]
    public void ReadBlock_BlockOfNoRecords_GivesAnEmptyBatch()
    {
        (List<string> blocks, CaptureFormatException? fault) = Read(
            CaptureFile("null", Block(0, []), BlockOf(Sample(1)), Block(0, []))
        );
        fault.ShouldBeNull();
        blocks.ShouldBe(["[]", Written([Sample(1)]), "[]"]);
    }

    /// <summary>The first record is whole. The second one has a body of an unknown type at its last byte.</summary>
    [Fact]
    public void ReadBlock_FaultInARecord_NamesItsPlaceAndTakesTheWholeBlock()
    {
        byte[] sound = BlockOf(Sample(1));
        byte[] first = Record(Sample(2));
        (List<string> blocks, CaptureFormatException? fault) = Read(
            CaptureFile("null", sound, Block(2, [.. first, 0, 0, 0, 0, 0, 4]))
        );
        blocks.ShouldBe([Written([Sample(1)]), "[]"]);
        ShouldBeAt(fault, CaptureError.UnionIndexOutOfRange, FirstBlock + sound.Length, first.Length + 5, 1);
    }

    /// <summary>Both records are whole. The count, one of them or the byte after them is wrong, and nothing shows which.</summary>
    [Fact]
    public void ReadBlock_BytesAfterTheLastRecord_TakeTheWholeBlock()
    {
        byte[] data = [.. Records([Sample(1), Sample(2)]), 0];
        (List<string> blocks, CaptureFormatException? fault) = Read(CaptureFile("null", Block(2, data)));
        blocks.ShouldBe(["[]"]);
        ShouldBeAt(fault, CaptureError.BlockTrailingBytes, FirstBlock);
    }

    /// <summary>
    /// An event with nothing in it counts 96. The reader gives the batch its limit, whatever the batch had before.
    /// </summary>
    [Fact]
    public void ReadBlock_AsMuchAsABatchMayHold_IsRead()
    {
        byte[] file = CaptureFile("null", Block(2, [.. Smallest, .. Smallest]));
        (List<string> blocks, CaptureFormatException? fault) = Read(file, limits: new() { MaxBatchBytes = 192 });
        fault.ShouldBeNull();
        EventsIn(blocks.ShouldHaveSingleItem()).ShouldBe(2);
    }

    /// <summary>The second event goes over the limit, and the first one is not given either.</summary>
    [Fact]
    public void ReadBlock_MoreThanABatchMayHold_IsRefused()
    {
        byte[] file = CaptureFile("null", Block(2, [.. Smallest, .. Smallest]));
        (List<string> blocks, CaptureFormatException? fault) = Read(file, limits: new() { MaxBatchBytes = 191 });
        blocks.ShouldBe(["[]"]);
        ShouldBeAt(fault, CaptureError.LimitExceeded, FirstBlock, 6, 1);
        (fault?.Limit, fault?.LimitValue).ShouldBe((CaptureLimitName.BatchBytes, 191));
    }

    /// <summary>Two entries in each map: the limit is for one map, not for both together.</summary>
    [Fact]
    public void ReadBlock_EachMapAsLargeAsTheLimit_IsRead()
    {
        StoredEvent stored = Sample(1, s_two, s_two);
        (List<string> blocks, CaptureFormatException? fault) = Read(
            CaptureFile("null", BlockOf(stored)),
            limits: new() { MaxMapEntries = 2 }
        );
        fault.ShouldBeNull();
        blocks.ShouldBe([Written([stored])]);
    }

    /// <summary>
    /// The place is the map's block that goes over: the only one, or the second of two. Before the maps, the record has 28
    /// bytes, and the empty map before the second one takes one more.
    /// </summary>
    [Theory]
    [InlineData("SystemProperties", nameof(MapForm.Plain), 28)]
    [InlineData("Properties", nameof(MapForm.Plain), 29)]
    [InlineData("SystemProperties", nameof(MapForm.Split), 34)]
    public void ReadBlock_MapOverTheLimit_IsRefusedAtItsBlock(string map, string form, int offset)
    {
        StoredEvent stored = string.Equals(map, "Properties", StringComparison.Ordinal)
            ? Sample(1, [], s_two)
            : Sample(1, s_two, []);
        byte[] file = CaptureFile("null", Block(1, Record(stored, Enum.Parse<MapForm>(form))));
        CaptureFormatException? fault = Read(file, limits: new() { MaxMapEntries = 1 }).Fault;
        ShouldBeAt(fault, CaptureError.LimitExceeded, FirstBlock, offset, 0);
        (fault?.Limit, fault?.LimitValue).ShouldBe((CaptureLimitName.MapEntries, 1));
    }

    /// <summary>Every value of the event has the same word in it, and its last byte, the type of the body, is wrong.</summary>
    [Fact]
    public void ReadBlock_FaultInARecord_HoldsNothingOfTheEvent()
    {
        const string Word = "secret";
        StoredProperty property = new(Word, BorrowedValue.OfText("secret"u8));
        StoredEvent stored = new()
        {
            SequenceNumber = 1,
            Offset = Word,
            EnqueuedTimeUtc = Word,
            SystemProperties = [property],
            Properties = [property],
            Body = null,
        };
        byte[] data = Record(stored);
        data[^1] = 4;
        CaptureFormatException fault = Read(CaptureFile("null", Block(1, data))).Fault.ShouldNotBeNull();
        fault.ToString().ShouldNotContain(Word);
        fault.Data.Count.ShouldBe(0);
    }

    /// <summary>What a reader of a log sees.</summary>
    [Fact]
    public void ReadBlock_FaultInARecord_IsToldWithBothPlaces()
    {
        byte[] file = CaptureFile("null", Block(1, [0, 0, 0, 0, 0, 4]));
        string start = $"Record 0 of the block at byte {FirstBlock}: ";
        const string Fault = "The index 2 of the Body union at byte 5 names none of its 2 branches.";
        Read(file).Fault.ShouldNotBeNull().Message.ShouldBe(start + Fault);
    }

    /// <summary>
    /// Once the batch and the buffers have grown, reading a block allocates its events and what they hold, and nothing else:
    /// as much as it takes to allocate the same objects by hand.
    /// </summary>
    [Fact]
    public void ReadBlock_OnceWarm_AllocatesOnlyTheEvents()
    {
        long byHand = 0;
        for (int i = 0; i < Rounds; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            AllocateByHand();
            byHand = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        AllocatedByABlock("null", 1).ShouldBe(byHand);
    }

    /// <summary>A null property, an empty byte string and an empty body cost no more than the event and its arrays.</summary>
    [Fact]
    public void ReadBlock_EmptyValuesOnceWarm_AllocateNoBytes()
    {
        StoredProperty[] own = [Null("k"), new("k", BorrowedValue.OfBytes([]))];
        StoredEvent stored = new()
        {
            SequenceNumber = 1,
            Offset = "",
            EnqueuedTimeUtc = "",
            SystemProperties = [],
            Properties = own,
            Body = ReadOnlyMemory<byte>.Empty,
        };
        long byHand = 0;
        for (int i = 0; i < Rounds; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(new string('x', 1));
            GC.KeepAlive(new string('x', 1));
            GC.KeepAlive(
                new StoredEvent
                {
                    SequenceNumber = 1,
                    Offset = "",
                    EnqueuedTimeUtc = "",
                    SystemProperties = [],
                    Properties = new StoredProperty[2],
                    Body = null,
                }
            );
            byHand = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        AllocatedByABlock("null", 1, stored).ShouldBe(byHand);
    }

    /// <summary>
    /// With <c>deflate</c>, a block also costs a decompressor. That is the same for a block of one event and of a hundred, so
    /// nothing grows with the data.
    /// </summary>
    [Fact]
    public void ReadBlock_DeflateOnceWarm_AllocatesADecompressorBesidesTheEvents()
    {
        long small = AllocatedByABlock("deflate", 1) - AllocatedByABlock("null", 1);
        long large = AllocatedByABlock("deflate", 100) - AllocatedByABlock("null", 100);
        small.ShouldBeInRange(1, MostForADecompressor);
        large.ShouldBe(small);
    }

    /// <summary>What the last of many equal blocks allocates, when everything has grown and is compiled.</summary>
    private static long AllocatedByABlock(string codec, int events, StoredEvent? stored = null)
    {
        byte[] data = Records([.. Enumerable.Repeat(stored ?? Sample(1), events)]);
        byte[] block = Block(events, string.Equals(codec, "null", StringComparison.Ordinal) ? data : Deflate(data));
        byte[] file = CaptureFile(codec, [.. Enumerable.Repeat(block, Rounds)]);
        CaptureHeader header = CaptureHeader.Read(file, CaptureLimits.Default);
        CaptureBlockReader reader = new(file, header, CaptureSchema.Observed, CaptureLimits.Default);
        CaptureBatch batch = new();
        long allocated = 0;
        for (int i = 0; i < Rounds; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            reader.ReadBlock(batch);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        return allocated;
    }

    /// <summary>
    /// The objects of <see cref="Sample"/>, without the decoder's own code: its two texts, five texts and one byte array in
    /// its properties, their two arrays, the body and the event.
    /// </summary>
    private static StoredEvent AllocateByHand()
    {
        GC.KeepAlive(new string('x', "x-opt-enqueued-time".Length));
        GC.KeepAlive(new string('x', "text".Length));
        GC.KeepAlive(new string('x', 1));
        GC.KeepAlive(new string('x', "bytes".Length));
        GC.KeepAlive(new byte[2]);
        GC.KeepAlive(new string('x', "double".Length));
        return new StoredEvent
        {
            SequenceNumber = 1,
            Offset = new string('x', "100".Length),
            EnqueuedTimeUtc = new string('x', "12/17/2026 10:21:14 PM".Length),
            SystemProperties = new StoredProperty[1],
            Properties = new StoredProperty[3],
            Body = new ReadOnlyMemory<byte>(new byte["hello".Length]),
        };
    }

    private static Gen<(StoredEvent[][] Events, byte[][] Stored, string Codec)> AnyFile { get; } =
        Gen.Select(Any.Array[0, 3].Array[1, 3], Gen.Enum<MapForm>(), Gen.Bool, (events, form, packed) =>
        {
            byte[][] stored =
            [
                .. events.Select(block =>
                    Block(block.Length, packed ? Deflate(Records(block, form)) : Records(block, form))
                ),
            ];
            return (events, stored, packed ? "deflate" : "null");
        });

    /// <summary>What was written comes back: every field, in the order stored, with both codecs and every form of a map.</summary>
    /// <remarks>
    /// <para><b>What this proves:</b> reading undoes writing, for files of up to three blocks of up to three events.</para>
    /// <para>
    /// <b>Why random inputs matter:</b> values of every length and type stand next to each other in ways that the shared
    /// cases do not list, so a value that reads one byte too few or too many shows.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> one to three blocks of up to three events. <c>Offset</c> and the time have up to six characters, a
    /// property's text up to eight, bodies up to 64 bytes,
    /// and each map up to three entries. Then how the maps are cut into blocks, and the codec.
    /// </para>
    /// </remarks>
    [Fact]
    public void ReadBlock_AnyFile_GivesTheEventsThatWereWritten()
    {
        AnyFile.Sample(file =>
        {
            (List<string> blocks, CaptureFormatException? fault) = Read(CaptureFile(file.Codec, file.Stored));
            fault.ShouldBeNull();
            blocks.ShouldBe(file.Events.Select(Written));
        });
    }

    /// <summary>A file cut inside a block gives every block before it, and an error.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this proves:</b> no cut inside a block is taken for the end of the file, and no whole block is lost. A cut at
    /// a later block's very start leaves a whole file (CAP-5), so it is not among the inputs.
    /// </para>
    /// <para><b>Why random inputs matter:</b> each place in a block fails in its own way.</para>
    /// <para><b>Parameters:</b> a file as above, which of its blocks is cut, and where.</para>
    /// </remarks>
    [Fact]
    public void ReadBlock_CutFile_GivesItsWholeBlocksAndAnError()
    {
        Gen.Select(AnyFile, Gen.Int[0, 2], Gen.Int[0, int.MaxValue])
            .Sample(
                (file, which, place) =>
                {
                    which %= file.Stored.Length;
                    int first = which == 0 ? 0 : 1;
                    int cut = first + (place % (file.Stored[which].Length - first));
                    int whole = CaptureFile(file.Codec, file.Stored[..which]).Length;
                    (List<string> blocks, CaptureFormatException? fault) = Read(
                        CaptureFile(file.Codec, file.Stored)[..(whole + cut)]
                    );
                    fault.ShouldNotBeNull();
                    // The marker is missing, so nothing of the cut block is given.
                    blocks.ShouldBe([.. file.Events[..which].Select(Written), "[]"]);
                }
            );
    }

    /// <summary>Damaged records give events or the documented exception, and never another one.</summary>
    /// <remarks>
    /// <para><b>What this proves:</b> whatever is wrong with a block's records, reading it ends, and a fault leaves no event.</para>
    /// <para>
    /// <b>Why random inputs matter:</b> nobody thinks of every way to damage a record. The framing and the count stay sound,
    /// so every change gets as far as the records.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> <c>events</c> and <c>form</c>: the records, one to three. <c>changes</c>: one to three bytes, each
    /// set to any value at any place. <c>schema</c>: the schema that they are read with.
    /// </para>
    /// </remarks>
    [Fact]
    public void ReadBlock_DamagedRecords_AreReadOrRefused()
    {
        Gen.Select(
                Any.Array[1, 3],
                Gen.Enum<MapForm>(),
                Gen.Select(Gen.Int[0, int.MaxValue], Gen.Byte).Array[1, 3],
                Gen.Enum<CaptureSchema>()
            )
            .Sample(
                (events, form, changes, schema) =>
                {
                    byte[] data = Records(events, form);
                    foreach ((int place, byte value) in changes)
                    {
                        data[place % data.Length] = value;
                    }
                    (List<string> blocks, CaptureFormatException? fault) = Read(
                        CaptureFile("null", Block(events.Length, data)),
                        schema
                    );
                    EventsIn(blocks.ShouldHaveSingleItem()).ShouldBe(fault is null ? events.Length : 0);
                    if (fault?.Record is long record)
                    {
                        record.ShouldBeInRange(0, events.Length - 1);
                        fault.Offset.ShouldBe(FirstBlock);
                        fault.DataOffset.ShouldNotBeNull().ShouldBeInRange(0, data.Length);
                    }
                }
            );
    }
}
