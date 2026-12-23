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
        only.EnqueuedTimeUtc.ShouldBe("then");
        only.SystemProperties.ShouldBeEmpty();
        only.Properties.ShouldBeEmpty();
        only.Body.ShouldBeNull();
    }

    [Fact]
    public void RemoveLast_BetweenTwoEvents_LeavesBothWhole()
    {
        CaptureBatch batch = Limited(long.MaxValue);
        Add(batch, 1);
        Add(batch, 2);
        batch.RemoveLast();
        Add(batch, 3);
        CaptureBatch expected = Limited(long.MaxValue);
        Add(expected, 1);
        Add(expected, 3);
        Written(batch.Events).ShouldBe(Written(expected.Events));
    }

    /// <summary>So that both languages refuse the same block: in Rust, its values stay behind until the batch is emptied.</summary>
    [Fact]
    public void StartEvent_AfterOneWasTakenOut_StillCountsThatOne()
    {
        CaptureBatch batch = Limited(192);
        for (int i = 0; i < 2; i++)
        {
            batch.StartEvent(0, 1, [], []);
            batch.EndEvent();
        }
        batch.RemoveLast();
        ShouldExceed(() => batch.StartEvent(12, 1, [], []), CaptureLimitName.BatchBytes, 192, 12);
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

    /// <summary>Whoever keeps an event can go on using it: neither the batch nor the input holds any of its memory.</summary>
    [Fact]
    public void Events_KeptAfterTheInputAndTheBatchAreUsedAgain_StayAsTheyWere()
    {
        byte[] file = CaptureFile("null", Block(1, Record(Sample(1))), Block(1, Record(Sample(2))));
        CaptureHeader header = CaptureHeader.Read(file, CaptureLimits.Default);
        CaptureBlockReader reader = new(file, header, CaptureSchema.Observed, CaptureLimits.Default);
        CaptureBatch batch = Limited(long.MaxValue);
        reader.ReadBlock(batch).ShouldBeTrue();
        StoredEvent kept = batch.Events[0];
        reader.ReadBlock(batch).ShouldBeTrue();
        Array.Fill(file, (byte)0xFF);
        Written([kept]).ShouldBe(Written([Sample(1)]));
    }
}
