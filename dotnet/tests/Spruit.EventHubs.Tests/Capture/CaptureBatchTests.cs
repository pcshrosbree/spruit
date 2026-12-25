using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;
using static Spruit.EventHubs.Tests.Capture.StoredEvents;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>A batch and its limit.</summary>
public sealed class CaptureBatchTests
{
    /// <summary>
    /// What <see cref="Add"/> counts, in the numbers that Rust has too: 96 for the event and 6 for its text, 40 and 5 for a
    /// property with text of two and three bytes in UTF-8, 40 and 3 for the other one, and 4 for the body.
    /// </summary>
    private const int Pieces = 96 + 6 + 40 + 5 + 40 + 3 + 4;

    private static CaptureBatch Limited(long maxBytes)
    {
        CaptureBatch batch = new();
        batch.Clear(maxBytes);
        return batch;
    }

    /// <summary>An event of one property in each map. Its record is said to start at byte 7.</summary>
    private static void Add(CaptureBatch batch, long sequenceNumber = 1)
    {
        batch.StartEvent(7, sequenceNumber, "100"u8, "now"u8);
        batch.AddSystemProperty("\u00E9"u8, BorrowedValue.OfText("\u20AC"u8));
        batch.AddProperty("d"u8, BorrowedValue.OfBytes("ef"u8));
        batch.EndEvent("body"u8);
    }

    private static long[] Numbers(CaptureBatch batch) => [.. batch.Events.Select(stored => stored.SequenceNumber)];

    [Fact]
    public void EndEvent_BatchAsLargeAsItsLimit_HasTheEvent()
    {
        CaptureBatch batch = Limited(Pieces);
        Add(batch);
        Numbers(batch).ShouldBe([1]);
    }

    /// <summary>Each lower limit is reached at another piece, and none of them lets the event in.</summary>
    [Fact]
    public void Add_BatchOverItsLimit_RefusesTheEvent()
    {
        for (int limit = 0; limit < Pieces; limit++)
        {
            CaptureBatch batch = Limited(limit);
            ShouldExceed(() => Add(batch), CaptureLimitName.BatchBytes, limit, 7);
            batch.Events.ShouldBeEmpty();
        }
    }

    /// <summary>What the events before it took counts too, the charge of each event included.</summary>
    [Fact]
    public void StartEvent_LimitUsedUpByEarlierEvents_IsRefused()
    {
        CaptureBatch batch = Limited(192);
        for (int i = 0; i < 2; i++)
        {
            batch.StartEvent(0, 1, [], []);
            batch.EndEvent();
        }
        ShouldExceed(() => batch.StartEvent(12, 1, [], []), CaptureLimitName.BatchBytes, 192, 12);
    }

    [Fact]
    public void StartEvent_AfterOneThatWasNotEnded_DropsThatOne()
    {
        CaptureBatch batch = Limited(long.MaxValue);
        batch.StartEvent(0, 1, "100"u8, "now"u8);
        batch.AddSystemProperty("lost"u8, BorrowedValue.Null);
        batch.AddProperty("lost"u8, BorrowedValue.Null);
        batch.StartEvent(0, 2, "200"u8, "then"u8);
        batch.EndEvent();
        StoredEvent only = batch.Events.ShouldHaveSingleItem();
        only.SequenceNumber.ShouldBe(2);
        only.Offset.ShouldBe("200");
        only.EnqueuedTimeUtc.ToArray().ShouldBe("then"u8.ToArray());
        only.SystemProperties.ToArray().ShouldBeEmpty();
        only.Properties.ShouldBeEmpty();
        only.Body.ShouldBeNull();
    }

    [Fact]
    public void StartEvent_NewBatchWithoutALimit_IsRefused()
    {
        CaptureBatch batch = new();
        ShouldExceed(() => batch.StartEvent(0, 1, [], []), CaptureLimitName.BatchBytes, 0, 0);
    }

    [Fact]
    public void Clear_FullBatch_HasItsWholeLimitAgain()
    {
        CaptureBatch batch = Limited(Pieces);
        for (int i = 0; i < 3; i++)
        {
            Add(batch, i);
            Numbers(batch).ShouldBe([i]);
            batch.Clear(Pieces);
            batch.Events.ShouldBeEmpty();
        }
    }

    /// <summary>The events of a block that is larger than any before make the batch's arrays grow, more than once.</summary>
    [Fact]
    public void Events_WhileTheBatchGrows_StayAsTheyWere()
    {
        CaptureBatch batch = Limited(long.MaxValue);
        for (int number = 0; number < 100; number++)
        {
            batch.StartEvent(0, number, [], BitConverter.GetBytes(number));
            batch.AddSystemProperty("a"u8, BorrowedValue.OfLong(number));
            batch.AddSystemProperty("b"u8, BorrowedValue.OfLong(-number));
            batch.EndEvent();
        }

        batch.Events.Count.ShouldBe(100);
        foreach (StoredEvent stored in batch.Events)
        {
            int number = (int)stored.SequenceNumber;
            stored.EnqueuedTimeUtc.ToArray().ShouldBe(BitConverter.GetBytes(number));
            stored.SystemProperties.ToArray().ShouldBe([Long("a", number), Long("b", -number)]);
        }
    }

    /// <summary>
    /// What the batch uses again must not grow with the number of blocks. It would grow seldom, by doubling, so only the sum over
    /// many blocks shows it.
    /// </summary>
    [Fact]
    public void Clear_AfterEachOfManyBlocks_AllocatesUnderTenBytesPerBlockOnAverage()
    {
        const int Blocks = 10_000;
        byte[] time = new byte[100];
        CaptureBatch batch = Limited(long.MaxValue);
        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int block = 0; block < Blocks; block++)
        {
            batch.StartEvent(0, block, [], time);
            batch.AddSystemProperty("x-opt-enqueued-time"u8, BorrowedValue.OfLong(block));
            batch.EndEvent();
            batch.Clear(long.MaxValue);
        }

        // Ten bytes for each block: a tenth of its time's text, and less than a third of its one property.
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.ShouldBeLessThan(10 * Blocks);
    }

    private static WeakReference ToTheArrayOf(ReadOnlyMemory<byte> bytes)
    {
        MemoryMarshal.TryGetArray(bytes, out ArraySegment<byte> segment).ShouldBeTrue();
        return new WeakReference(segment.Array);
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Dictionary<string, WeakReference> FillAndClear(CaptureBatch batch)
    {
        // Enough events for the arrays to grow, so that the first event's piece is in one that the batch no longer has.
        for (int number = 0; number < 10; number++)
        {
            batch.StartEvent(0, number, "100"u8, "now"u8);
            batch.AddSystemProperty("system"u8, BorrowedValue.OfBytes("a"u8));
            batch.AddProperty("own"u8, BorrowedValue.OfBytes("b"u8));
            batch.EndEvent("body"u8);
        }
        StoredEvent first = batch.Events[0];
        StoredEvent last = batch.Events[^1];
        Dictionary<string, WeakReference> values = new(StringComparer.Ordinal)
        {
            ["the first event's system property"] = ToTheArrayOf(first.SystemProperties.Span[0].Bytes),
            ["the last event's system property"] = ToTheArrayOf(last.SystemProperties.Span[0].Bytes),
            ["the application property"] = ToTheArrayOf(last.Properties[0].Bytes),
            ["the body"] = ToTheArrayOf(last.Body.ShouldNotBeNull()),
            ["the offset"] = new WeakReference(last.Offset),
            ["the first event's time"] = ToTheArrayOf(first.EnqueuedTimeUtc),
        };
        batch.Clear(long.MaxValue);
        return values;
    }

    /// <summary>A program that waits before it reads the next block must not keep the values of the last one in memory.</summary>
    [Fact]
    public void Clear_FullBatch_KeepsNoneOfItsValues()
    {
        CaptureBatch batch = Limited(long.MaxValue);
        Dictionary<string, WeakReference> values = FillAndClear(batch);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        values.Where(value => value.Value.IsAlive).Select(value => value.Key).ShouldBeEmpty();
        GC.KeepAlive(batch);
    }
}
