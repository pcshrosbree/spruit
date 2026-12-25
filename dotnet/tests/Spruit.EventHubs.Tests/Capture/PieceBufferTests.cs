using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>The array that a batch cuts into pieces.</summary>
public sealed class PieceBufferTests
{
    [Fact]
    public void End_AfterADroppedPiece_GivesOnlyWhatCameLater()
    {
        PieceBuffer<int> buffer = new();
        buffer.Add([1]);
        ReadOnlyMemory<int> first = buffer.End();
        buffer.Add([2, 3]);
        buffer.Drop();
        buffer.Add([4]);

        buffer.End().ToArray().ShouldBe([4]);
        first.ToArray().ShouldBe([1]);
        buffer.End().ToArray().ShouldBeEmpty();
    }

    /// <summary>The array does not grow here, so the pieces that were given out share it with the one that is dropped.</summary>
    [Fact]
    public void Drop_InTheArrayOfEarlierPieces_LeavesThemAsTheyWere()
    {
        PieceBuffer<int> buffer = new();
        buffer.Add([9, 9, 9, 9, 9, 9, 9, 9]);
        buffer.Clear();

        buffer.Add([1]);
        ReadOnlyMemory<int> first = buffer.End();
        buffer.Add([2]);
        buffer.Drop();
        buffer.Add([3]);
        ReadOnlyMemory<int> second = buffer.End();

        MemoryMarshal.TryGetArray(first, out ArraySegment<int> one).ShouldBeTrue();
        MemoryMarshal.TryGetArray(second, out ArraySegment<int> other).ShouldBeTrue();
        other.Array.ShouldBeSameAs(one.Array);
        first.ToArray().ShouldBe([1]);
        second.ToArray().ShouldBe([3]);
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ReadOnlyMemory<StoredProperty> First, WeakReference Dropped) DropWhileGrowing(
        PieceBuffer<StoredProperty> buffer
    )
    {
        buffer.Add([StoredEvents.Long("a", 1)]);
        buffer.Add([StoredEvents.Long("b", 2), StoredEvents.Long("c", 3)]);
        buffer.Add([StoredEvents.Long("d", 4)]);
        buffer.Add([StoredEvents.Long("e", 5)]);
        ReadOnlyMemory<StoredProperty> first = buffer.End();
        StoredProperty lost = new("lost", BorrowedValue.OfBytes("value"u8));
        buffer.Add([lost]);
        MemoryMarshal.TryGetArray(first, out ArraySegment<StoredProperty> old).ShouldBeTrue();
        // Fills the array and one more, whatever its length is.
        for (int i = first.Length; i < old.Array.ShouldNotBeNull().Length; i++)
        {
            buffer.Add([StoredEvents.Long("f", 6)]);
        }
        buffer.Drop();
        MemoryMarshal.TryGetArray(lost.Bytes, out ArraySegment<byte> value).ShouldBeTrue();
        return (first, new WeakReference(value.Array));
    }

    /// <summary>A piece that was given out keeps the array from before the growth, but not what was dropped from it.</summary>
    [Fact]
    public void Drop_AfterTheArrayGrew_KeepsNoneOfTheDroppedValues()
    {
        PieceBuffer<StoredProperty> buffer = new();
        (ReadOnlyMemory<StoredProperty> first, WeakReference dropped) = DropWhileGrowing(buffer);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        dropped.IsAlive.ShouldBeFalse();
        first.ToArray().Select(entry => entry.Long).ShouldBe([1, 2, 3, 4, 5]);
        GC.KeepAlive(buffer);
    }

    /// <summary>The memory that a small block takes must not grow with the number of blocks.</summary>
    [Fact]
    public void Clear_ThenTheSameAgain_AllocatesNothing()
    {
        PieceBuffer<long> buffer = new();

        Allocations
            .InRounds(10, () =>
            {
                buffer.Clear();
                for (int i = 0; i < 100; i++)
                {
                    buffer.Add([1, 2, 3]);
                    buffer.End();
                }
            })
            .ShouldBe(0);
    }

    [Fact]
    public void Add_PiecesOneByOne_AllocatesLittle()
    {
        const int Most = 1 << 16;
        PieceBuffer<long> buffer = new();
        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < Most; i++)
        {
            buffer.Add([i]);
        }

        // Twice the last array at most, since each is half as long as the next.
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.ShouldBeLessThan(3L * Most * sizeof(long));
        buffer.End().Length.ShouldBe(Most);
    }
}
