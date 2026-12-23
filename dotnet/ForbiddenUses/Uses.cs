using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace ForbiddenUses;

/// <summary>
/// One use of everything that a library must not use, so that `just dotnet-forbidden-uses` can check that each is reported. A
/// comment that starts with "proves:" names the rule, and the entry of the list, for the lines up to the next one.
/// </summary>
internal static class Uses
{
    internal static void Run()
    {
        // proves: RS0030 P:System.DateTime.Now
        _ = DateTime.Now;
        // proves: RS0030 P:System.DateTime.UtcNow
        _ = DateTime.UtcNow;
        // proves: RS0030 P:System.DateTime.Today
        _ = DateTime.Today;
        // proves: RS0030 P:System.DateTimeOffset.Now
        _ = DateTimeOffset.Now;
        // proves: RS0030 P:System.DateTimeOffset.UtcNow
        _ = DateTimeOffset.UtcNow;
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.Int32)
        _ = Task.Delay(1);
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.TimeSpan)
        _ = Task.Delay(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.Int32,System.Threading.CancellationToken)
        _ = Task.Delay(1, CancellationToken.None);
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Threading.CancellationToken)
        _ = Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
        // proves: RS0030 T:System.Diagnostics.Stopwatch
        _ = Stopwatch.GetTimestamp();
        // proves: RS0030 P:System.Environment.TickCount
        _ = Environment.TickCount;
        // proves: RS0030 P:System.Environment.TickCount64
        _ = Environment.TickCount64;
        // proves: RS0030 T:System.Threading.Timer
        _ = new Timer(_ => { });
        // proves: RS0030 T:System.Timers.Timer
        _ = new System.Timers.Timer(1);
        // proves: RS0030 M:System.Threading.PeriodicTimer.#ctor(System.TimeSpan)
        _ = new PeriodicTimer(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.CancellationTokenSource.#ctor(System.Int32)
        _ = new CancellationTokenSource(1);
        // proves: RS0030 M:System.Threading.CancellationTokenSource.#ctor(System.TimeSpan)
        _ = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.Tasks.Task.WaitAsync(System.TimeSpan)
        _ = Task.CompletedTask.WaitAsync(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.Tasks.Task.WaitAsync(System.TimeSpan,System.Threading.CancellationToken)
        _ = Task.CompletedTask.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        // proves: RS0030 M:System.Threading.Tasks.Task`1.WaitAsync(System.TimeSpan)
        _ = Task.FromResult(1).WaitAsync(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.Tasks.Task`1.WaitAsync(System.TimeSpan,System.Threading.CancellationToken)
        _ = Task.FromResult(1).WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
        // proves: RS0030 P:System.TimeProvider.System
        _ = TimeProvider.System;
        // proves: RS0030 M:System.Threading.Thread.Sleep(System.Int32)
        Thread.Sleep(1);
        // proves: RS0030 M:System.Threading.Thread.Sleep(System.TimeSpan)
        Thread.Sleep(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.Channels.Channel.CreateUnbounded``1
        _ = Channel.CreateUnbounded<int>();
        // proves: RS0030 M:System.Threading.Channels.Channel.CreateUnbounded``1(System.Threading.Channels.UnboundedChannelOptions)
        _ = Channel.CreateUnbounded<int>(new UnboundedChannelOptions());
        // proves: RS0030 M:System.Threading.Channels.Channel.CreateUnboundedPrioritized``1
        _ = Channel.CreateUnboundedPrioritized<int>();
        // proves: RS0030 M:System.Threading.Channels.Channel.CreateUnboundedPrioritized``1(System.Threading.Channels.UnboundedPrioritizedChannelOptions{``0})
        _ = Channel.CreateUnboundedPrioritized(new UnboundedPrioritizedChannelOptions<int>());
        // proves: RS0030 M:System.Threading.Tasks.TaskCompletionSource.#ctor
        _ = new TaskCompletionSource();
        // proves: RS0030 M:System.Threading.Tasks.TaskCompletionSource.#ctor(System.Object)
        _ = new TaskCompletionSource("state");
        // proves: RS0030 M:System.Threading.Tasks.TaskCompletionSource`1.#ctor
        _ = new TaskCompletionSource<int>();
        // proves: RS0030 M:System.Threading.Tasks.TaskCompletionSource`1.#ctor(System.Object)
        _ = new TaskCompletionSource<int>("state");
        // proves: RS0030 T:System.Runtime.CompilerServices.Unsafe
        _ = Unsafe.SizeOf<int>();
        // proves: RS0030 T:System.Runtime.InteropServices.MemoryMarshal
        _ = MemoryMarshal.AsBytes<int>([1]);
        // proves: RS0030 T:System.Runtime.InteropServices.NativeMemory
        _ = typeof(NativeMemory);
        // proves: RS0030 T:System.Runtime.InteropServices.Marshal
        _ = Marshal.SizeOf<int>();
        // proves: RS0030 T:System.Runtime.InteropServices.CollectionsMarshal
        _ = CollectionsMarshal.AsSpan(new List<int>());
        // proves: RS0030 M:System.GC.AllocateUninitializedArray``1(System.Int32,System.Boolean)
        _ = GC.AllocateUninitializedArray<byte>(1);
        // proves: RS0030 T:System.IO.Compression.DeflateStream
        _ = new DeflateStream(Stream.Null, CompressionMode.Decompress);
        // proves: RS0030 T:System.IO.Compression.GZipStream
        _ = new GZipStream(Stream.Null, CompressionMode.Decompress);
        // proves: RS0030 T:System.IO.Compression.ZLibStream
        _ = new ZLibStream(Stream.Null, CompressionMode.Decompress);
        // proves: RS0030 T:System.IO.Compression.BrotliStream
        _ = new BrotliStream(Stream.Null, CompressionMode.Decompress);
        // proves: nothing
    }

    // The three attributes are on members: RS0030 does not report one on a local function. `just lint` does, in the libraries.
    // proves: RS0030 T:System.Runtime.CompilerServices.UnsafeAccessorAttribute
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_size")]
    internal static extern ref int Size(List<int> list);

    // proves: RS0030 T:System.Runtime.CompilerServices.UnsafeAccessorTypeAttribute
    internal static void Take([UnsafeAccessorType("System.String")] object value) => _ = value;

    // proves: RS0030 T:System.Runtime.CompilerServices.SkipLocalsInitAttribute
    [SkipLocalsInit]
    internal static void Skip() { }
    // proves: nothing
}

/// <summary>The rules that Spruit raises to errors, one use each.</summary>
// proves: IDE0250
internal struct NeverChanges
{
    public NeverChanges(int value) => Value = value;

    public int Value { get; }
}

internal struct Counter
{
    private int _count;

    // proves: IDE0251
    public int Read() => _count;

    // proves: nothing
    public void Add() => _count++;
}

internal static class Rules
{
    // proves: MA0168
    internal static void Change(in Counter counter) => counter.Add();

    internal static void CatchAll()
    {
        // proves: nothing
        try
        {
            Console.WriteLine();
        }
        // proves: CA1031
        catch (Exception)
        {
            Console.WriteLine();
        }
    }
}
