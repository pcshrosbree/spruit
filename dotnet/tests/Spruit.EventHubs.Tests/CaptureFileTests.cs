using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Shouldly;
using Spruit.EventHubs.Capture;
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
    private static byte[] FileOfBlocks(params int[] counts)
    {
        const int MarkerLength = 16;
        byte[] file = Case(TwoBlocks);
        ReadOnlySpan<byte> marker = file.AsSpan(file.Length - MarkerLength);
        byte[] header = file[..(file.AsSpan().IndexOf(marker) + MarkerLength)];
        List<byte> bytes = [.. header];
        long number = 0;
        foreach (int count in counts)
        {
            List<byte> records = [];
            for (int index = 0; index < count; index++)
            {
                records.AddRange(RecordOf(++number));
            }
            bytes.AddRange(AvroBytes.Long(count));
            bytes.AddRange(AvroBytes.Sized([.. records]));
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
    private sealed class WatchedMemory(byte[] bytes, Action asked) : MemoryManager<byte>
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
