namespace Spruit.Spikes.Allocations;

/// <summary>What a long read does to the garbage collector, after a warm-up.</summary>
internal static class GcReport
{
    private const int WarmUp = 10;

    private static long s_lastIndex;
    private static long s_promoted;
    private static long s_looked;
    private static long s_mostHeap;
    private static long s_fileBytes;

    public static void Run(Reading reading, int passes)
    {
        s_fileBytes = reading.FileBytes;
        for (int i = 0; i < WarmUp; i++)
        {
            reading.Pass();
        }
        long heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        s_lastIndex = GC.GetGCMemoryInfo(GCKind.Any).Index;
        reading.AfterBlock = (_, _) => Look();
        int[] before = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();
        long events = 0;
        long allocated = 0;
        for (int i = 0; i < passes; i++)
        {
            Steps steps = reading.Pass();
            events += steps.Events;
            allocated += steps.Total;
        }
        Look();
        // A collection of generation 1 also counts as one of generation 0, and so on.
        int all = GC.CollectionCount(0) - before[0];
        int atLeastOne = GC.CollectionCount(1) - before[1];
        int two = GC.CollectionCount(2) - before[2];
        TimeSpan paused = GC.GetTotalPauseDuration() - pauseBefore;
        long heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        Console.WriteLine($"runtime {Environment.Version}, server {System.Runtime.GCSettings.IsServerGC}");
        Console.WriteLine($"events {events} allocated {allocated}");
        Console.WriteLine($"collections gen0 {all - atLeastOne} gen1 {atLeastOne - two} gen2 {two}");
        Console.WriteLine($"looked at {s_looked} of {all} collections");
        Console.WriteLine($"kept by those, without the file {s_promoted}");
        Console.WriteLine($"heap after a full collection: before {heapBefore}, after {heapAfter}");
        Console.WriteLine($"largest heap seen after a collection {s_mostHeap}");
        Console.WriteLine($"paused {paused.TotalMilliseconds:F1} ms (on a busy computer: not a result)");
    }

    /// <summary>
    /// Adds what the last collection kept, if there was one since the last look. If there were more, the others are not
    /// looked at. A look allocates a little itself, outside what the steps count.
    /// </summary>
    private static void Look()
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
        if (info.Index == s_lastIndex)
        {
            return;
        }
        s_looked++;
        s_lastIndex = info.Index;
        s_mostHeap = Math.Max(s_mostHeap, info.HeapSizeBytes);
        // The file is one large array of this program's own, which a collection of generation 2 counts each time.
        s_promoted += info.PromotedBytes - (info.Generation == 2 ? s_fileBytes : 0);
    }
}
