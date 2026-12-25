using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Spruit.Spikes.Amqp.Memory;

// Counts events and bytes over all links, and says when every link has nothing left to come.
internal sealed class Meter(Leak leak)
{
    private long _events;
    private readonly Lock _lock = new();
    private long _wireBytes;
    private long _bodyBytes;
    private long _smallest = long.MaxValue;
    private long _largest = -1;
    private long _last;
    private long _longest;
    private int _busy;
    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long Events => Interlocked.Read(ref _events);

    public long WireBytes => Interlocked.Read(ref _wireBytes);

    public Task Expect(int links)
    {
        _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _busy, links);
        Interlocked.Exchange(ref _last, Stopwatch.GetTimestamp());
        Interlocked.Exchange(ref _longest, 0);
        return _idle.Task;
    }

    // How long no event has come, from Expect on: the time since the last one, or a longer gap before it. So a
    // silence shows even if nobody looked while it lasted.
    public TimeSpan Silence
    {
        get
        {
            TimeSpan now = Stopwatch.GetElapsedTime(Volatile.Read(ref _last));
            var longest = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _longest));
            return now > longest ? now : longest;
        }
    }

    private void Arrived()
    {
        long now = Stopwatch.GetTimestamp();
        long gap = now - Interlocked.Exchange(ref _last, now);
        long longest = Interlocked.Read(ref _longest);
        while (gap > longest)
        {
            long found = Interlocked.CompareExchange(ref _longest, gap, longest);
            if (found == longest)
            {
                break; // else another link's event has just put its own gap there
            }

            longest = found;
        }
    }

    // The bodies received so far: all their bytes, the smallest and the largest. A message without data
    // counts as -1, so that it shows.
    public (long Bytes, long Smallest, long Largest) Bodies
    {
        get
        {
            lock (_lock)
            {
                return (_bodyBytes, _largest < 0 && _smallest == long.MaxValue ? 0 : _smallest, Math.Max(_largest, 0));
            }
        }
    }

    public void Message(ReadOnlySpan<byte> message)
    {
        long body = Encoded.Body(message);
        Interlocked.Add(ref _wireBytes, message.Length);
        lock (_lock)
        {
            _bodyBytes += body;
            _smallest = Math.Min(_smallest, body);
            _largest = Math.Max(_largest, body);
        }
    }

    public void Count()
    {
        Arrived();
        leak.After(Interlocked.Increment(ref _events));
    }

    public void LinkIdle()
    {
        if (Interlocked.Decrement(ref _busy) == 0)
        {
            _idle.TrySetResult();
        }
    }
}

// Memory kept on purpose, to show that a reading sees it. The shapes: steady, a block of BlockSize
// whenever that much is owed; steps, a tenth of the total at each tenth of the run; late, the whole
// total at once after nine tenths of it. Bytes counts what is kept, without any overhead.
internal sealed class Leak(string kind, string shape, double bytesPerEvent, long from, long to)
{
    private const int BlockSize = 256;
    private readonly Lock _lock = new();
    private readonly List<byte[]> _managed = [];
    private long _bytes;

    public string Kind => kind;

    public long Bytes => Interlocked.Read(ref _bytes);

    // none, or KIND SHAPE BYTES-FOR-EACH-EVENT. Anything else is refused: a run with a leak that wasn't
    // understood would look like a run without one.
    public static Leak Parse(string text, long from, long to)
    {
        string[] parts = text.Split(' ');
        return text == "none" ? new Leak("none", "steady", 0, 0, 0)
            : parts.Length == 3
            && parts[0] is "managed" or "native"
            && parts[1] is "steady" or "steps" or "late"
            && double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double bytes)
            && bytes > 0
                ? new Leak(parts[0], parts[1], bytes, from, to)
            : throw new UsageException("--leak is none, or a kind, a shape and the bytes for each event");
    }

    public void After(long events)
    {
        if (kind == "none" || events <= from || events > to)
        {
            return;
        }

        double total = bytesPerEvent * (to - from);
        long seen = events - from;
        long length = to - from;
        double owed = shape switch
        {
            "steady" => bytesPerEvent * seen,
            "steps" => total * (seen * 10 / length) / 10,
            _ => seen >= length * 9 / 10 ? total : 0,
        };
        if (owed - Bytes < BlockSize)
        {
            return;
        }

        lock (_lock)
        {
            while (owed - _bytes >= BlockSize)
            {
                Keep();
                Interlocked.Add(ref _bytes, BlockSize);
            }
        }
    }

    private unsafe void Keep()
    {
        if (kind == "managed")
        {
            _managed.Add(new byte[BlockSize]);
            return;
        }

        // SAFETY: the block is BlockSize bytes long and is never freed: that is the leak.
        void* block = NativeMemory.Alloc(BlockSize);
        NativeMemory.Fill(block, BlockSize, 0x5A);
    }
}

// One reading, after two full, blocking, compacting collections with finalizers run between them.
internal sealed record Reading(
    long Managed,
    long Malloc,
    long Rest,
    long Allocated,
    long Resident,
    long Committed,
    long MallocFree,
    long Collection,
    int Threads
)
{
    public static Reading Take()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GCMemoryInfo gc = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        MallInfo2 malloc = MallInfo2.Read();
        Dictionary<string, long> status = Status();
        return new Reading(
            gc.HeapSizeBytes - gc.FragmentedBytes,
            checked((long)(malloc.InUse + malloc.Mapped)),
            status["RssAnon"] * 1024 - gc.TotalCommittedBytes,
            GC.GetTotalAllocatedBytes(precise: true),
            status["VmRSS"] * 1024,
            gc.TotalCommittedBytes,
            checked((long)malloc.Free),
            gc.Index,
            (int)status["Threads"]
        );
    }

    private static Dictionary<string, long> Status()
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines("/proc/self/status"))
        {
            string[] parts = line.Split([':', '\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out long v))
            {
                values[parts[0]] = v;
            }
        }

        return values;
    }
}

// glibc's struct mallinfo2, field by field.
[StructLayout(LayoutKind.Sequential)]
internal struct MallInfo2
{
    private nuint _arena;
    private nuint _ordblks;
    private nuint _smblks;
    private nuint _hblks;
    private nuint _hblkhd;
    private nuint _usmblks;
    private nuint _fsmblks;
    private nuint _uordblks;
    private nuint _fordblks;
    private nuint _keepcost;

    public readonly nuint InUse => _uordblks;

    public readonly nuint Mapped => _hblkhd;

    public readonly nuint Free => _fordblks;

    public static MallInfo2 Read() => Native();

    // Whether this process's allocations are glibc's own: blocks taken the way .NET and its native
    // libraries take them have to show in glibc's count.
    public static unsafe bool Serves()
    {
        const int Blocks = 64;
        const int Size = 4096;
        void*[] taken = new void*[Blocks];
        nuint before = Read().InUse;
        for (int i = 0; i < Blocks; i++)
        {
            taken[i] = NativeMemory.Alloc(Size);
        }

        nuint after = Read().InUse;
        foreach (void* block in taken)
        {
            // SAFETY: each block came from Alloc above and is freed once.
            NativeMemory.Free(block);
        }

        return after >= before + (nuint)(Blocks * Size / 2);
    }

    [DllImport("libc", EntryPoint = "mallinfo2")]
    private static extern MallInfo2 Native();
}
