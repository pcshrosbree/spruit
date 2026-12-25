using System.Runtime.CompilerServices;
using System.Text;
using Spruit.EventHubs;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.Spikes.Allocations;

/// <summary>
/// Compares what a pass allocated with a ledger: the objects that the decoded events must have cost, each with its size.
/// What is left over is what the ledger does not explain.
/// </summary>
internal static class BytesReport
{
    /// <summary>An array's header, its type and its length, before its elements.</summary>
    private const int ArrayHead = 24;

    /// <summary>The read-only list around an array: its header, its type and the array.</summary>
    private const int ListOfKeys = 24;

    /// <summary>A text's header, its type, its length and the zero at its end.</summary>
    private const int TextHead = 22;

    /// <summary>From this size on, an object goes to the large object heap.</summary>
    private const int LargeObject = 85_000;

    private static readonly SortedDictionary<string, (long Count, long Bytes)> s_ledger = new(StringComparer.Ordinal);
    private static long s_large;

    public static void Run(Reading reading, int passes)
    {
        Steps[] all = new Steps[passes];
        for (int i = 0; i < passes; i++)
        {
            all[i] = reading.Pass();
        }
        Steps last = all[^1];
        long[] late = [.. all[(passes / 2)..].Select(steps => steps.Total)];
        Console.WriteLine($"runtime {Environment.Version}, passes {passes}");
        Console.WriteLine($"total per pass, second half: least {late.Min()}, most {late.Max()}");
        Console.WriteLine($"first pass {all[0].Total}");
        Console.WriteLine($"blocks {last.Blocks} events {last.Events}");
        Console.WriteLine($"step header {last.Header}");
        Console.WriteLine($"step schema {last.Schema}");
        Console.WriteLine($"step construct {last.Construct}");
        Console.WriteLine($"step first-block {last.FirstBlock}");
        Console.WriteLine($"step later-blocks {last.LaterBlocks}");
        Console.WriteLine($"step resolve {last.Resolve}");
        Console.WriteLine($"step end {last.End}");

        reading.AfterBlock = Count;
        reading.Pass();
        reading.AfterBlock = null;
        long read = Sum("read ");
        long resolved = Sum("resolve ");
        foreach ((string place, (long count, long bytes)) in s_ledger)
        {
            double perEvent = (double)count / last.Events;
            Console.WriteLine($"ledger {place}: count {count} ({perEvent:F3} per event), bytes {bytes}");
        }
        Console.WriteLine($"large objects in the ledger {s_large}");
        long later = last.LaterBlocks / Math.Max(1, last.Blocks - 1);
        Console.WriteLine($"first read minus mean later read {last.FirstBlock - later}");
        Console.WriteLine($"unexplained read {last.FirstBlock + last.LaterBlocks - read}");
        Console.WriteLine($"unexplained resolve {last.Resolve - resolved}");
        double each = (double)last.Total / last.Events;
        Console.WriteLine($"per event {each:F1}");
    }

    private static long Sum(string start) =>
        s_ledger.Where(line => line.Key.StartsWith(start, StringComparison.Ordinal)).Sum(line => line.Value.Bytes);

    private static void Count(List<StoredEvent> stored, List<EventHubsEvent> events)
    {
        foreach (StoredEvent one in stored)
        {
            Text("read Offset text", one.Offset);
            Entries("read system property", one.SystemProperties.Span, inBatch: true);
            Entries("read property", one.Properties, inBatch: false);
            if (one.Body is { Length: > 0 } body)
            {
                Add("read body", Rounded(ArrayHead + (long)body.Length));
            }
        }
        for (int i = 0; i < events.Count; i++)
        {
            EventHubsEvent one = events[i];
            Add("resolve EventHubsEvent", SizeOf<EventHubsEvent>());
            Array("resolve annotations array", one.Annotations.Entries);
            if (!ReferenceEquals(one.Properties.Entries, stored[i].Properties))
            {
                Array("resolve properties array", one.Properties.Entries);
            }
            if (one.Dropped.Count > 0)
            {
                Add(
                    "resolve dropped keys array",
                    Rounded(ArrayHead + ((long)one.Dropped.Count * Unsafe.SizeOf<DroppedKey>()))
                );
                Add("resolve dropped keys list", ListOfKeys);
            }
            if (
                one.PartitionKey is { } key
                && !stored[i]
                    .SystemProperties.ToArray()
                    .Any(own => own.Kind is PropertyKind.String && ReferenceEquals(own.Text, key))
            )
            {
                Text("resolve partition key from a Kafka key", key);
            }
            if (!ReferenceEquals(one.Fields, MessageFields.None))
            {
                Add("resolve MessageFields", SizeOf<MessageFields>());
            }
        }
    }

    /// <summary>The entries of a map. Those in the batch are in an array that is used again, with the hub's own keys made once.</summary>
    private static void Entries(string place, ReadOnlySpan<StoredProperty> entries, bool inBatch)
    {
        if (!inBatch)
        {
            Array($"{place} array", entries);
        }
        foreach (StoredProperty entry in entries)
        {
            if (!inBatch || !ReferenceEquals(SystemKeys.ToText(Encoding.UTF8.GetBytes(entry.Key)), entry.Key))
            {
                Text($"{place} key", entry.Key);
            }
            if (entry.Kind is PropertyKind.String)
            {
                Text($"{place} text", entry.Text);
            }
            else if (entry.Kind is PropertyKind.Bytes && entry.Bytes.Length > 0)
            {
                Add($"{place} bytes", Rounded(ArrayHead + (long)entry.Bytes.Length));
            }
        }
    }

    private static void Array(string place, ReadOnlySpan<StoredProperty> entries)
    {
        if (entries.Length > 0)
        {
            Add(place, Rounded(ArrayHead + ((long)entries.Length * Unsafe.SizeOf<StoredProperty>())));
        }
    }

    private static void Text(string place, string text)
    {
        if (text.Length > 0)
        {
            Add(place, Rounded(TextHead + (2L * text.Length)));
        }
    }

    private static void Add(string place, long bytes)
    {
        (long count, long before) = s_ledger.GetValueOrDefault(place);
        s_ledger[place] = (count + 1, before + bytes);
        if (bytes >= LargeObject)
        {
            s_large++;
        }
    }

    private static long Rounded(long bytes) => (bytes + 7) & ~7L;

    private static long SizeOf<T>()
        where T : class => Sizes<T>.Bytes;

    /// <summary>What one object of a class takes, measured once.</summary>
    private static class Sizes<T>
        where T : class
    {
        public static readonly long Bytes = Measure();

        private static long Measure()
        {
            RuntimeHelpers.GetUninitializedObject(typeof(T));
            long before = GC.GetAllocatedBytesForCurrentThread();
            object made = RuntimeHelpers.GetUninitializedObject(typeof(T));
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            GC.KeepAlive(made);
            return bytes;
        }
    }
}
