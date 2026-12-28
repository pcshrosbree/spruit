using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

// proves: IDE1006 namespace
namespace badNamespace;

// proves: nothing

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
        GC.KeepAlive(Task.Delay(1));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.TimeSpan)
        GC.KeepAlive(Task.Delay(TimeSpan.FromSeconds(1)));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.Int32,System.Threading.CancellationToken)
        GC.KeepAlive(Task.Delay(1, CancellationToken.None));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Threading.CancellationToken)
        GC.KeepAlive(Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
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
        GC.KeepAlive(Task.CompletedTask.WaitAsync(TimeSpan.FromSeconds(1)));
        // proves: RS0030 M:System.Threading.Tasks.Task.WaitAsync(System.TimeSpan,System.Threading.CancellationToken)
        GC.KeepAlive(Task.CompletedTask.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
        // proves: RS0030 M:System.Threading.Tasks.Task`1.WaitAsync(System.TimeSpan)
        GC.KeepAlive(Task.FromResult(1).WaitAsync(TimeSpan.FromSeconds(1)));
        // proves: RS0030 M:System.Threading.Tasks.Task`1.WaitAsync(System.TimeSpan,System.Threading.CancellationToken)
        GC.KeepAlive(Task.FromResult(1).WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
        // proves: nothing
        using var semaphore = new SemaphoreSlim(1);
        // Allowed: these take a token and no timeout.
        semaphore.Wait(CancellationToken.None);
        GC.KeepAlive(semaphore.WaitAsync(CancellationToken.None));
        // proves: RS0030 M:System.Threading.SemaphoreSlim.Wait(System.Int32)
        _ = semaphore.Wait(1);
        // proves: RS0030 M:System.Threading.SemaphoreSlim.Wait(System.TimeSpan)
        _ = semaphore.Wait(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.SemaphoreSlim.Wait(System.Int32,System.Threading.CancellationToken)
        _ = semaphore.Wait(1, CancellationToken.None);
        // proves: RS0030 M:System.Threading.SemaphoreSlim.Wait(System.TimeSpan,System.Threading.CancellationToken)
        _ = semaphore.Wait(TimeSpan.FromSeconds(1), CancellationToken.None);
        // proves: RS0030 M:System.Threading.SemaphoreSlim.WaitAsync(System.Int32)
        GC.KeepAlive(semaphore.WaitAsync(1));
        // proves: RS0030 M:System.Threading.SemaphoreSlim.WaitAsync(System.TimeSpan)
        GC.KeepAlive(semaphore.WaitAsync(TimeSpan.FromSeconds(1)));
        // proves: RS0030 M:System.Threading.SemaphoreSlim.WaitAsync(System.Int32,System.Threading.CancellationToken)
        GC.KeepAlive(semaphore.WaitAsync(1, CancellationToken.None));
        // proves: RS0030 M:System.Threading.SemaphoreSlim.WaitAsync(System.TimeSpan,System.Threading.CancellationToken)
        GC.KeepAlive(semaphore.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None));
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
        // proves: RS0030 T:System.IO.Compression.ZstandardStream
        _ = new ZstandardStream(Stream.Null, CompressionMode.Decompress);
        // proves: RS0030 T:System.IO.Compression.BrotliDecoder
        _ = typeof(BrotliDecoder);
        // proves: RS0030 T:System.IO.Compression.ZipArchive
        _ = new ZipArchive(Stream.Null);
        // proves: RS0030 T:Azure.Storage.Blobs.BlobClient
        _ = typeof(Azure.Storage.Blobs.BlobClient);
        // proves: RS0030 T:Azure.Storage.Blobs.BlobContainerClient
        _ = typeof(Azure.Storage.Blobs.BlobContainerClient);
        // proves: RS0030 T:Azure.Storage.Blobs.BlobServiceClient
        _ = typeof(Azure.Storage.Blobs.BlobServiceClient);
        // proves: RS0030 T:Azure.Storage.Blobs.Specialized.AppendBlobClient
        _ = typeof(Azure.Storage.Blobs.Specialized.AppendBlobClient);
        // proves: RS0030 T:Azure.Storage.Blobs.Specialized.BlobBaseClient
        _ = typeof(Azure.Storage.Blobs.Specialized.BlobBaseClient);
        // proves: RS0030 T:Azure.Storage.Blobs.Specialized.BlobLeaseClient
        _ = typeof(Azure.Storage.Blobs.Specialized.BlobLeaseClient);
        // proves: RS0030 T:Azure.Storage.Blobs.Specialized.BlockBlobClient
        _ = typeof(Azure.Storage.Blobs.Specialized.BlockBlobClient);
        // proves: RS0030 T:Azure.Storage.Blobs.Specialized.PageBlobClient
        _ = typeof(Azure.Storage.Blobs.Specialized.PageBlobClient);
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

/// <summary>More rules that are errors under dotnet/, with one use or more for each.</summary>
// proves: MA0053
public class NotSealed
{
    // proves: IDE0044
    private int _neverAssigned = 1;

    // proves: nothing
    internal int Read() => _neverAssigned;
}

internal static class MoreRules
{
    internal static void Drop(Func<Task> work)
    {
        // proves: MA0134
        _ = work();
        // proves: nothing
    }

    internal static int Var(string text)
    {
        // Allowed: the call names its type.
        var second = TimeSpan.FromSeconds(1);
        Console.WriteLine(second);
        // proves: IDE0008 built-in type
        var length = text.Length;
        // proves: IDE0008 other type
        var output = Console.Out;
        // proves: nothing
        output.WriteLine();
        return length;
    }

    // proves: IDE0300
    internal static int[] Initializer() => new int[] { 1, 2 };

    // proves: IDE0301
    internal static int[] Empty() => Array.Empty<int>();

    // proves: IDE0303
    internal static System.Collections.Immutable.ImmutableArray<int> Create() =>
        System.Collections.Immutable.ImmutableArray.Create(1, 2);

    // proves: IDE0305
    internal static List<int> Fluent(int[] numbers) => numbers.ToList();

    // proves: IDE1006 parameter
    internal static void Parameter(int Size) => Console.WriteLine(Size);

    // proves: IDE1006 method
    internal static void badMethod() { }

    // proves: IDE1006 property
    internal static int badProperty => 1;

    // proves: IDE1006 event
    internal static event EventHandler? badEvent;

    // proves: nothing
    internal static void Raise() => badEvent?.Invoke(null, EventArgs.Empty);

    internal static int Locals()
    {
        // Allowed: a constant is PascalCase, a local one too.
        const int Two = 2;
        // proves: IDE1006 local
        int BadLocal = 1;
        // proves: nothing
        return badFunction() + BadLocal + Two;

        // proves: IDE1006 local function
        static int badFunction() => 1;
        // proves: nothing
    }
}

// proves: IDE1006 interface
internal interface NoPrefix { }

// proves: IDE1006 type parameter
internal static class Generic<Item> { }

// proves: IDE1006 class
internal static class badClass { }

// proves: IDE1006 delegate
internal delegate void badDelegate();

// proves: IDE1006 enum
internal enum badEnum
{
    None,
}

// proves: IDE1006 struct
internal readonly struct badStruct { }

// proves: nothing

internal static class LibraryRules
{
    // proves: MA0191
    internal static string Null() => null!;
    // proves: nothing
}
