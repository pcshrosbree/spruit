using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests;

/// <summary>
/// The plain read of a file. The shared cases say which events and errors come out. The tests here are about when it reads,
/// what the error says, and a lack of memory.
/// </summary>
public sealed class CaptureFileTests
{
    private const string BadEvent = "bad-event-before-a-damaged-block";
    private const string DamagedBlock = "damage-in-a-later-block";
    private const string TwoBlocks = "hole-between-two-blocks";

    private static byte[] Case(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "stream", name, "blobs", "events.avro"));

    /// <summary>The numbers of the events that come out, and the error that ends the loop.</summary>
    private static (List<long> Numbers, Exception? Error) Read(IEnumerable<EventHubsEvent> events)
    {
        List<long> numbers = [];
        Exception? error = Record.Exception(() =>
        {
            foreach (EventHubsEvent found in events)
            {
                numbers.Add(found.SequenceNumber);
            }
        });
        return (numbers, error);
    }

    [Fact]
    public void ReadEvents_AnEventAtFault_NamesItsPlaceAndTheEventBeforeIt()
    {
        (List<long> numbers, Exception? thrown) = Read(CaptureFile.ReadEvents(Case(BadEvent)));

        numbers.ShouldBe([1]);
        CaptureFormatException error = thrown.ShouldBeOfType<CaptureFormatException>();
        error.Error.ShouldBe(CaptureError.OffsetUnusable);
        error.SequenceNumber.ShouldBe(2);
        error.LastSequenceNumber.ShouldBe(1);
        error.Record.ShouldBe(1);
        error.DataOffset.ShouldBeNull();
        error.Limit.ShouldBeNull();
        error.Message.ShouldBe(
            $"Record 1 of the block at byte {error.Offset}: The event with the sequence number 2 has no usable offset."
                + " The last event before it has the sequence number 1."
        );
    }

    /// <summary>The place is that of the event's own block, and not that of the file's first one.</summary>
    [Fact]
    public void ReadEvents_AnEventAtFaultInALaterBlock_NamesThatBlock()
    {
        const int MarkerLength = 16;
        byte[] file = Case("same-number-after-an-empty-block");

        CaptureFormatException error = Read(CaptureFile.ReadEvents(file))
            .Error.ShouldBeOfType<CaptureFormatException>();

        error.Error.ShouldBe(CaptureError.SequenceNumberNotRising);
        error.Record.ShouldBe(0);
        // A block starts right after the marker that ends the one before it.
        ReadOnlySpan<byte> marker = file.AsSpan(file.Length - MarkerLength);
        int lastButOne = file.AsSpan(0, file.Length - MarkerLength).LastIndexOf(marker);
        error.Offset.ShouldBe(lastButOne + MarkerLength);
    }

    [Fact]
    public void ReadEvents_ADamagedBlock_NamesTheEventBeforeIt()
    {
        (List<long> numbers, Exception? thrown) = Read(CaptureFile.ReadEvents(Case(DamagedBlock)));

        numbers.ShouldBe([1]);
        CaptureFormatException error = thrown.ShouldBeOfType<CaptureFormatException>();
        error.Error.ShouldBe(CaptureError.BadSyncMarker);
        error.SequenceNumber.ShouldBeNull();
        error.LastSequenceNumber.ShouldBe(1);
        error.Message.ShouldEndWith(" The last event before it has the sequence number 1.");
    }

    /// <summary>A number can be 0 or lower, and is still that of the last event.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ReadEvents_ADamagedBlockAfterANumberBelowOne_NamesThatNumber(int number)
    {
        byte[] file = Case(DamagedBlock);
        ReadOnlySpan<byte> marker = "spruit-test-sync"u8;
        // Behind the header come the block's count, in one byte, its size, in two, and then the first event's number.
        int place = file.AsSpan().IndexOf(marker) + marker.Length + 3;
        file[place].ShouldBe(AvroBytes.Long(1).Single());
        file[place] = AvroBytes.Long(number).Single();

        (List<long> numbers, Exception? thrown) = Read(CaptureFile.ReadEvents(file));

        numbers.ShouldBe([number]);
        thrown.ShouldBeOfType<CaptureFormatException>().LastSequenceNumber.ShouldBe(number);
    }

    [Fact]
    public void ReadEvents_AFaultBeforeTheFirstEvent_NamesNoEventBeforeIt()
    {
        (List<long> numbers, Exception? thrown) = Read(CaptureFile.ReadEvents(Case("damage-in-the-first-block")));

        numbers.ShouldBeEmpty();
        thrown.ShouldBeOfType<CaptureFormatException>().LastSequenceNumber.ShouldBeNull();
    }

    [Fact]
    public void ReadEvents_ADamagedHeader_ThrowsFromTheLoopAndNotFromTheCall()
    {
        IEnumerable<EventHubsEvent> events = CaptureFile.ReadEvents(Case("header-damaged"));

        Read(events).Error.ShouldBeOfType<CaptureFormatException>().Error.ShouldBe(CaptureError.BadMagic);
    }

    [Fact]
    public void ReadEvents_ALimitThatALaterBlockGoesOver_GivesTheEventsBeforeIt()
    {
        // The first block has one event and the second one two.
        byte[] file = Case("damage-after-the-last-event-of-a-block");
        CaptureLimits limits = CaptureLimits.Default with { MaxBlockRecords = 1 };

        (List<long> numbers, Exception? thrown) = Read(CaptureFile.ReadEvents(file, limits));

        numbers.ShouldBe([1]);
        CaptureFormatException error = thrown.ShouldBeOfType<CaptureFormatException>();
        error.Limit.ShouldBe(CaptureLimitName.BlockRecords);
        error.LastSequenceNumber.ShouldBe(1);
    }

    [Theory]
    [InlineData(BadEvent)]
    [InlineData(DamagedBlock)]
    public void MoveNext_AfterTheError_IsAtTheEnd(string name)
    {
        using IEnumerator<EventHubsEvent> events = CaptureFile.ReadEvents(Case(name)).GetEnumerator();
        Should.Throw<CaptureFormatException>(() =>
        {
            while (events.MoveNext()) { }
        });

        events.MoveNext().ShouldBeFalse();
    }

    [Fact]
    public void ReadEvents_ASecondLoop_ReadsTheFileAgain()
    {
        byte[] file = Case(TwoBlocks);
        IEnumerable<EventHubsEvent> events = CaptureFile.ReadEvents(file);

        for (int loop = 0; loop < 2; loop++)
        {
            (List<long> numbers, Exception? error) = Read(events);
            error.ShouldBeNull();
            numbers.ShouldBe([1, 2, 4, 5]);
        }
        // So it was the file that was read again, and not what the first loop had found.
        file[0]++;
        Read(events).Error.ShouldBeOfType<CaptureFormatException>().Error.ShouldBe(CaptureError.BadMagic);
    }

    /// <summary>
    /// The bytes throw at each step at which the reader asks for them. The events that come out are always those of whole
    /// blocks (CAP-3).
    /// </summary>
    [Fact]
    public void ReadEvents_ALackOfMemory_EndsTheLoopWithoutTheBlocksEvents()
    {
        // One event in the first block, two in the second, one in the third.
        byte[] file = FileOfBlocks(1, 2, 1);
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int step = 1; ; step++)
        {
            int asked = 0;
            // No array can be that long, so the runtime itself throws OutOfMemoryException, at once.
            using WatchedMemory memory = new(file, () => _ = ++asked == step ? new byte[int.MaxValue] : null);
            (List<long> numbers, Exception? thrown) = Read(CaptureFile.ReadEvents(memory.Memory));
            if (thrown is null)
            {
                numbers.ShouldBe([1, 2, 3, 4]);
                break;
            }
            thrown.ShouldBeOfType<OutOfMemoryException>();
            seen.Add(string.Join(' ', numbers));
        }
        // The last one is a lack of memory at the end of the file, after all blocks.
        seen.ShouldBe(["", "1", "1 2 3", "1 2 3 4"], ignoreOrder: true);
    }

    /// <summary>The body of an event that the program has let go can be collected while the next block is read.</summary>
    [Fact]
    public void ReadEvents_WhileABlockIsRead_HoldsNoEventOfTheOneBeforeButTheLast()
    {
        WeakReference? body = null;
        bool? alive = null;
        using WatchedMemory memory = new(FileOfBlocks(2, 1), () =>
        {
            if (body is not null)
            {
                GC.Collect();
                alive ??= body.IsAlive;
            }
        });
        using IEnumerator<EventHubsEvent> events = CaptureFile.ReadEvents(memory.Memory).GetEnumerator();
        body = NextBody(events);
        events.MoveNext().ShouldBeTrue();
        alive.ShouldBeNull("the second event is in the first block");

        events.MoveNext().ShouldBeTrue();

        alive.ShouldBe(false);
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference NextBody(IEnumerator<EventHubsEvent> events)
    {
        events.MoveNext().ShouldBeTrue();
        MemoryMarshal.TryGetArray(events.Current.Body, out ArraySegment<byte> body).ShouldBeTrue();
        return new WeakReference(body.Array);
    }

    /// <summary>The step to an event of a block that is decoded already. Decoding a block has tests of its own.</summary>
    [Fact]
    public void MoveNext_WithinABlock_AllocatesNothing()
    {
        const int Rounds = 10;
        const int Steps = Rounds * Allocations.Groups;
        using IEnumerator<EventHubsEvent> events = CaptureFile.ReadEvents(FileOfBlocks(1 + Steps)).GetEnumerator();
        events.MoveNext().ShouldBeTrue();
        bool more = true;

        long allocated = Allocations.InRounds(Rounds, () => more &= events.MoveNext());

        allocated.ShouldBe(0);
        more.ShouldBeTrue();
        events.Current.SequenceNumber.ShouldBe(1 + Steps);
    }

    /// <summary>
    /// Whoever keeps an event can go on using it: neither the file nor what the reader uses again holds any of its memory
    /// (decision 0036).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadEvents_KeptAfterTheFileIsReadAndOverwritten_StayAsTheyWere(bool allPropertiesKept)
    {
        byte[] file = FileOf([
            [StoredEvents.Record(EventOf(1, "one", allPropertiesKept))],
            [StoredEvents.Record(EventOf(2, "two", allPropertiesKept))],
        ]);
        List<EventHubsEvent> kept = [.. CaptureFile.ReadEvents(file)];
        Array.Fill(file, (byte)0xFF);

        kept.Select(found => found.SequenceNumber).ShouldBe([1, 2]);
        foreach ((EventHubsEvent found, string word) in kept.Zip(["one", "two"]))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(word);
            found.Offset.ShouldBe(word);
            found.Body.ToArray().ShouldBe(bytes);
            BytesOf(found.Properties, "own bytes").ShouldBe(bytes);
            BytesOf(found.Annotations, "annotation of bytes").ShouldBe(bytes);
            found.Dropped.ShouldBe(allPropertiesKept ? [] : [new DroppedKey(DroppedPlace.Property, word)]);
            found.PartitionKey.ShouldBe(word);
            TextOf(found.Annotations, "annotation").ShouldBe(word);
            TextOf(found.Properties, "own").ShouldBe(word);
            MessageFields fields = found.Fields;
            fields.Subject.ShouldBe(word);
            fields.UserId.ShouldNotBeNull().ToArray().ShouldBe(bytes);
        }
    }

    private static StoredProperty[] SystemOf(string word) =>
        [
            StoredEvents.Long("x-opt-enqueued-time", 0),
            new("x-opt-partition-key", BorrowedValue.OfText(Encoding.UTF8.GetBytes(word))),
            new("annotation", BorrowedValue.OfText(Encoding.UTF8.GetBytes(word))),
            new("subject", BorrowedValue.OfText(Encoding.UTF8.GetBytes(word))),
            new("user-id", BorrowedValue.OfBytes(Encoding.UTF8.GetBytes(word))),
        ];

    /// <summary>
    /// An event with this word in every value. Its last two properties are dropped if their keys are the same. If all are kept,
    /// the program gets the very array that the decoder made.
    /// </summary>
    private static StoredEvent EventOf(long number, string word, bool allPropertiesKept)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(word);
        return new StoredEvent
        {
            SequenceNumber = number,
            Offset = word,
            SystemProperties = (StoredProperty[])
                [.. SystemOf(word), new("annotation of bytes", BorrowedValue.OfBytes(bytes))],
            Properties =
            [
                new("own", BorrowedValue.OfText(bytes)),
                new("own bytes", BorrowedValue.OfBytes(bytes)),
                StoredEvents.Long(word, 1),
                StoredEvents.Long(allPropertiesKept ? word + "2" : word, 2),
            ],
            Body = bytes,
        };
    }

    private static byte[] BytesOf(EventProperties entries, string key)
    {
        entries.TryGetValue(key, out PropertyValue value).ShouldBeTrue();
        value.TryGetBytes(out ReadOnlyMemory<byte> bytes).ShouldBeTrue();
        return bytes.ToArray();
    }

    private static string? TextOf(EventProperties entries, string key)
    {
        entries.TryGetValue(key, out PropertyValue value).ShouldBeTrue();
        value.TryGetString(out string? text).ShouldBeTrue();
        return text;
    }

    /// <summary>
    /// Once the reader's memory has grown, an event of which nothing is dropped costs its record and what a program can get of
    /// it, and nothing else (decision 0036). The event has no time among its fields: such a time is read from a text.
    /// </summary>
    [Fact]
    public void ReadBlock_EverythingKeptOnceWarm_AllocatesOnlyTheEventAndWhatItHolds()
    {
        const int Rounds = 10;
        StoredProperty[] system = SystemOf("word");
        byte[] file = FileOf([
            .. Enumerable
                .Range(1, Rounds * Allocations.Groups)
                .Select(number => (byte[][])[StoredEvents.Record(StoredEvents.Sample(number, system))]),
        ]);
        CaptureFileReader reader = new(file, CaptureLimits.Default, new ReadState());
        bool read = true;
        long allocated = Allocations.InRounds(Rounds, () => read &= reader.ReadBlock());
        read.ShouldBeTrue();
        reader.Events.ShouldHaveSingleItem().Properties.Count.ShouldBe(3);

        EventHubsEvent? kept = null;
        long byHand = Allocations.InRounds(Rounds, () => kept = AllocateByHand());
        GC.KeepAlive(kept);
        allocated.ShouldBe(byHand);
    }

    /// <summary>
    /// The objects of the event of <see cref="ReadBlock_EverythingKeptOnceWarm_AllocatesOnlyTheEventAndWhatItHolds"/>, without the reader's
    /// own code.
    /// </summary>
    private static EventHubsEvent AllocateByHand()
    {
        // The annotation's key, its value, the subject, and the user id.
        GC.KeepAlive(new string('x', "annotation".Length));
        GC.KeepAlive(new string('x', "word".Length));
        GC.KeepAlive(new string('x', "word".Length));
        GC.KeepAlive(new byte["word".Length]);
        // The application properties: three keys, a text and two bytes.
        GC.KeepAlive(new string('x', "text".Length));
        GC.KeepAlive(new string('x', 1));
        GC.KeepAlive(new string('x', "bytes".Length));
        GC.KeepAlive(new byte[2]);
        GC.KeepAlive(new string('x', "double".Length));
        return new EventHubsEvent
        {
            SequenceNumber = 1,
            Offset = new string('x', "100".Length),
            StoredBody = new byte["hello".Length],
            EnqueuedTime = default,
            MergeTime = default,
            PartitionKey = new string('x', "word".Length),
            Properties = new EventProperties(new StoredProperty[3]),
            Annotations = new EventProperties(new StoredProperty[1]),
            Fields = new MessageFields(),
            Dropped = [],
        };
    }

    /// <summary>A program can only catch the public type.</summary>
    [Fact]
    public void ReadEvents_AnyByteChanged_ThrowsThePublicErrorOrNone()
    {
        byte[] file = Case(TwoBlocks);
        int refused = 0;
        for (int at = 0; at < file.Length; at++)
        {
            foreach (byte flip in (byte[])[1, 0x80, 0xFF])
            {
                file[at] ^= flip;
                if (Read(CaptureFile.ReadEvents(file)).Error is Exception error)
                {
                    error.ShouldBeOfType<CaptureFormatException>($"byte {at}");
                    refused++;
                }
                file[at] ^= flip;
            }
        }
        refused.ShouldBeGreaterThan(file.Length);
    }

    /// <summary>A file with blocks of this many events each, numbered from 1.</summary>
    internal static byte[] FileOfBlocks(params int[] counts) => FileFrom(1, counts);

    /// <summary>The same, numbered from <paramref name="first"/>.</summary>
    internal static byte[] FileFrom(long first, params int[] counts)
    {
        long number = first;
        return FileOf([
            .. counts.Select(count => (byte[][])[.. Enumerable.Range(0, count).Select(_ => RecordOf(number++))]),
        ]);
    }

    /// <summary>A file with these blocks of records, and the header of a file of the shared cases.</summary>
    private static byte[] FileOf(byte[][][] blocks)
    {
        const int MarkerLength = 16;
        byte[] file = Case(TwoBlocks);
        ReadOnlySpan<byte> marker = file.AsSpan(file.Length - MarkerLength);
        byte[] header = file[..(file.AsSpan().IndexOf(marker) + MarkerLength)];
        List<byte> bytes = [.. header];
        foreach (byte[][] records in blocks)
        {
            bytes.AddRange(AvroBytes.Long(records.Length));
            bytes.AddRange(AvroBytes.Sized([.. records.SelectMany(record => record)]));
            bytes.AddRange(marker);
        }
        return [.. bytes];
    }

    /// <summary>A record with a time, an offset, a body and nothing else, in the form that Capture writes (CAP-10).</summary>
    private static byte[] RecordOf(long number) =>
        [
            .. AvroBytes.Long(number),
            .. AvroBytes.Sized("100"u8.ToArray()),
            .. AvroBytes.Sized([]),
            .. AvroBytes.Long(1),
            .. AvroBytes.Sized("x-opt-enqueued-time"u8.ToArray()),
            .. AvroBytes.Long(0),
            .. AvroBytes.Long(1),
            AvroBytes.End,
            AvroBytes.End,
            .. AvroBytes.Long(1),
            .. AvroBytes.Sized("body"u8.ToArray()),
        ];

    /// <summary>Bytes that say when the reader asks for them.</summary>
    internal sealed class WatchedMemory(byte[] bytes, Action asked) : MemoryManager<byte>
    {
        // The one of the base class asks for the bytes to learn how many there are.
        public override Memory<byte> Memory => CreateMemory(bytes.Length);

        public override Span<byte> GetSpan()
        {
            asked();
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() => throw new NotSupportedException();

#pragma warning disable IDISP010 // The base method is abstract, so there is nothing to call.
        protected override void Dispose(bool disposing) { }
#pragma warning restore IDISP010
    }
}
