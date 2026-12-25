using Xunit;

namespace Spruit.EventHubs.Tests;

/// <summary>
/// The classes with tests that use <see cref="Allocations"/>. They run one after the other, and beside no other test of this
/// assembly: another test can use up the room or force a collection.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public static class MeasuringTests
{
    public const string Name = "Tests that measure allocations";
}

/// <summary>Measures what code allocates once it is warm. Only for tests in <see cref="MeasuringTests"/>.</summary>
internal static class Allocations
{
    /// <summary>How many groups of calls are measured. The first half is the warm-up.</summary>
    public const int Groups = 20;

    /// <summary>
    /// How much the process can allocate in one measurement before the runtime may collect. The runtime sets that much aside
    /// twice, for small objects and for large ones. The test that needs the most takes about 70 MB.
    /// </summary>
    private const long Room = 128L * 1024 * 1024;

    /// <summary>
    /// The bytes that a group of <paramref name="rounds"/> calls allocates on this thread, as <see cref="Middle"/> takes it
    /// from all groups. The runtime does not collect meanwhile.
    /// </summary>
    /// <remarks>
    /// The runtime can allocate for itself on whichever thread is running, and the thread's counter does not tell whose an
    /// allocation is. Where all groups allocate the same otherwise, one more in a single group does not move the middle
    /// value, and one more in each group always does. One in fewer than half of the groups can be missed, whoever makes it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">As for <see cref="WithoutCollections"/>.</exception>
    public static long InRounds(int rounds, Action action) => WithoutCollections(() => Measure(rounds, action));

    /// <summary>
    /// Gives what <paramref name="measure"/> gives, if the runtime does not collect meanwhile. All that is measured has to come
    /// after a warm-up inside.
    /// </summary>
    /// <remarks>
    /// If memory is short, a full collection empties the runtime's shared array pool. <c>DeflateStream</c> takes a buffer from
    /// there, and the next one then costs a new array on this thread.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The runtime has collected, or cannot do without it, so there is no measurement.
    /// </exception>
    public static T WithoutCollections<T>(Func<T> measure)
    {
        if (!GC.TryStartNoGCRegion(Room))
        {
            throw new InvalidOperationException($"The runtime has no room for {Room} bytes without a collection.");
        }
        T measured;
        bool isMeasured = false;
        try
        {
            // The start itself can collect in full, and the pool is emptied by a finalizer after that.
            GC.WaitForPendingFinalizers();
            measured = measure();
            isMeasured = true;
        }
        finally
        {
            if (!isMeasured)
            {
                EndAfterAnError();
            }
        }
        // The runtime throws here if it has collected since the start, or if the time has ended for another reason.
        GC.EndNoGCRegion();
        return measured;
    }

    private static void EndAfterAnError()
    {
        try
        {
            GC.EndNoGCRegion();
        }
        catch (InvalidOperationException)
        {
            // The runtime has collected. The error of the code that is measured says more, and must come out.
        }
    }

    private static long Measure(int rounds, Action action)
    {
        long[] allocated = new long[Groups];
        for (int i = 0; i < Groups; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int round = 0; round < rounds; round++)
            {
                action();
            }
            allocated[i] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        return Middle(allocated);
    }

    /// <summary>The middle value of the second half, or the upper one of the two in the middle.</summary>
    public static long Middle(long[] allocated)
    {
        long[] warm = allocated[(allocated.Length / 2)..];
        Array.Sort(warm);
        return warm[warm.Length / 2];
    }
}
