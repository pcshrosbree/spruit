namespace Spruit.EventHubs.Tests;

/// <summary>Measures what code allocates once it is warm.</summary>
internal static class Allocations
{
    /// <summary>How many groups of calls are measured. The first half is the warm-up.</summary>
    public const int Groups = 20;

    /// <summary>
    /// The bytes that a group of <paramref name="rounds"/> calls allocates on this thread, as <see cref="Middle"/> takes it
    /// from all groups.
    /// </summary>
    /// <remarks>
    /// The runtime can allocate for itself on whichever thread is running, and the thread's counter does not tell whose an
    /// allocation is. Where all groups allocate the same otherwise, one more in a single group does not move the middle
    /// value, and one more in each group always does. One in fewer than half of the groups can be missed, whoever makes it.
    /// </remarks>
    public static long InRounds(int rounds, Action action)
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
