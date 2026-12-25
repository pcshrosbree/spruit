using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>The array that a batch cuts into pieces.</summary>
[Collection(MeasuringTests.Name)]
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

    private static T[] ArrayOf<T>(ReadOnlyMemory<T> piece)
    {
        MemoryMarshal.TryGetArray(piece, out ArraySegment<T> segment).ShouldBeTrue();
        return segment.Array.ShouldNotBeNull();
    }

    /// <summary>
    /// Each piece keeps its array in memory. If all of them were copied each time that there is no room, a block would take up
    /// to four times what its pieces need.
    /// </summary>
    /// <param name="length">
    /// The items of each piece, added one by one. With three, a piece is open each time that the array is full.
    /// </param>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Add_OneMoreThanFits_TakesNoSecondRoomForEndedPieces(int length)
    {
        // Little more than a power of two, which is the worst for an array that doubles.
        int pieces = ((1 << 16) / length) + 1;
        PieceBuffer<long> buffer = new();
        HashSet<long[]> arrays = [];
        for (int i = 0; i < pieces; i++)
        {
            for (int item = 0; item < length; item++)
            {
                buffer.Add([i]);
            }
            ReadOnlyMemory<long> piece = buffer.End();
            piece.ToArray().ShouldBe(Enumerable.Repeat((long)i, length));
            arrays.Add(ArrayOf(piece));
        }

        arrays.Sum(array => array.Length).ShouldBeLessThan(5 * pieces * length / 2);
    }

    /// <summary>A piece that is not ended goes on in the new array, whole.</summary>
    [Fact]
    public void Add_WhileAPieceIsOpen_KeepsItTogether()
    {
        PieceBuffer<int> buffer = new();
        buffer.Add([1, 2, 3, 4]);
        int room = ArrayOf(buffer.End()).Length;
        buffer.Clear();
        buffer.Add([1, 2]);
        ReadOnlyMemory<int> first = buffer.End();
        int[] open = [.. Enumerable.Range(3, room - 2)];
        buffer.Add(open);
        // The array is full, and the open piece does not start at its first place.
        int[] more = [.. Enumerable.Range(100, 2 * room)];
        buffer.Add(more);
        ReadOnlyMemory<int> second = buffer.End();

        ArrayOf(second).ShouldNotBeSameAs(ArrayOf(first));
        first.ToArray().ShouldBe([1, 2]);
        second.ToArray().ShouldBe([.. open, .. more]);
        ArrayOf(second).Length.ShouldBe(open.Length + more.Length, "no more than needed, where doubling is not enough");
    }

    /// <summary>What counts is how much room the array has, and not how much of it was used when a piece did not fit.</summary>
    [Fact]
    public void Clear_BlocksOfTheSameUnevenPieces_AllocateNothing()
    {
        PieceBuffer<long> buffer = new();
        long[] items = new long[8];
        long allocated = Allocations.InRounds(10, () =>
        {
            buffer.Add(items.AsSpan(0, 1));
            buffer.End();
            buffer.Add(items);
            buffer.End();
            buffer.CountBlock();
            buffer.Clear();
        });
        allocated.ShouldBe(0);
    }

    /// <summary>A block of so many pieces with one item each. Gives the array of the last one.</summary>
    private static long[] Block(PieceBuffer<long> buffer, int pieces)
    {
        buffer.Clear();
        ReadOnlyMemory<long> last = default;
        for (int piece = 0; piece < pieces; piece++)
        {
            buffer.Add([piece]);
            last = buffer.End();
        }
        buffer.CountBlock();
        return ArrayOf(last);
    }

    /// <summary>
    /// The block that made the array grow counts whole, also what went into earlier arrays. The memory goes when the next block
    /// starts, since the last one is still in use.
    /// </summary>
    [Fact]
    public void Clear_SixteenSmallBlocksBehindALargeOne_GivesTheArrayBack()
    {
        // The last array begins at a power of two and holds the last piece alone.
        const int Large = (4 * PieceBuffer<long>.AlwaysKept) + 1;
        PieceBuffer<long> buffer = new();
        long[] large = Block(buffer, Large);
        for (int block = 0; block < SpareRoom.Blocks; block++)
        {
            Block(buffer, PieceBuffer<long>.AlwaysKept).ShouldBeSameAs(large, $"block {block}");
        }

        long[] next = Block(buffer, 1);

        next.Length.ShouldBeLessThan(100);
        Block(buffer, 1).ShouldBeSameAs(next, "the count starts again");
    }

    [Fact]
    public void Clear_SmallBlocksBehindOneThatIsAlwaysKept_KeepTheArray()
    {
        PieceBuffer<long> buffer = new();
        long[] kept = Block(buffer, PieceBuffer<long>.AlwaysKept);
        for (int block = 0; block < 3 * SpareRoom.Blocks; block++)
        {
            Block(buffer, 1).ShouldBeSameAs(kept, $"block {block}");
        }
    }

    [Fact]
    public void Release_BehindFifteenSmallBlocks_StartsTheCountAgain()
    {
        PieceBuffer<long> buffer = new();
        Block(buffer, 4 * PieceBuffer<long>.AlwaysKept);
        for (int block = 1; block < SpareRoom.Blocks; block++)
        {
            Block(buffer, 1);
        }

        buffer.Release();

        long[] next = Block(buffer, 1);
        Block(buffer, 1).ShouldBeSameAs(next);
    }

    [Fact]
    public void Release_AfterALargeBlock_StartsWithASmallArray()
    {
        PieceBuffer<long> buffer = new();
        buffer.Add(new long[100_000]);
        buffer.Release();

        buffer.Add([1]);

        ReadOnlyMemory<long> piece = buffer.End();
        piece.ToArray().ShouldBe([1]);
        ArrayOf(piece).Length.ShouldBeLessThan(100);
    }
}
