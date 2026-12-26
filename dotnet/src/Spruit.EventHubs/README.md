# Spruit.EventHubs

Spruit.EventHubs is the [Spruit](https://github.com/pcshrosbree/spruit) package that reads from
Azure Event Hubs. It is designed to read each partition as one continuous stream: old events from
the Capture files in Azure Storage, recent ones from the hub over AMQP. It switches between the
two sources as often as it needs to. Each switch is called a seam. At each seam, it checks for
continuity; if it cannot prove continuity there, it reports a gap.

**Status: early development.** So far the package reads one Capture file, from a local disk
or from bytes that a program supplies. Nothing in it reads from Azure Storage or from the hub yet.

```csharp
using Spruit.EventHubs;

try
{
    foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(path))
    {
        Console.WriteLine($"{found.SequenceNumber} {found.EnqueuedTime:O}");
    }
}
catch (CaptureFormatException error)
{
    // The events before the fault have been printed.
    Console.Error.WriteLine(error.Message);
}
```

From F#, the same call works: `for found in CaptureFile.ReadEventsFromFile path do`.

This call decodes one block of the file at a time, so the file can be larger than the memory. It
must not change while the loop runs: Spruit notices only some changes. If the disk fails at bytes
that the loop needs, it throws an `IOException` or an `UnauthorizedAccessException`, after the events
of the blocks before them.
`CaptureFile.ReadEvents(bytes)` reads a file whose bytes are all in memory, in the same way.

`ReadEventsFromFile` blocks its thread while it reads. An asynchronous program uses another call, which
gives the same events and errors about the file and leaves the thread free while it waits for the disk:

```csharp
await foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFileAsync(path, cancellationToken))
{
    Console.WriteLine($"{found.SequenceNumber} {found.EnqueuedTime:O}");
}
```

Each such loop has a thread of its own for the disk. If opening the file, asking for its length or one
read takes longer than five minutes, the loop throws a `TimeoutException`. If closing it takes longer,
the loop just ends, and the file may still be open. Another overload takes another limit.
Decoding keeps a thread busy in both calls, for one block at a time.

The decoder has limits, so the memory that a damaged or hostile file can make it use is bounded.
The bound is not tight: a crafted file of less than 1 MB can need almost 2 GB. If memory runs out,
the loop throws an `OutOfMemoryException`. A sound file can go over a limit too, for instance with a
very large block. The loop then throws a `CaptureFormatException` whose `Error` is
`CaptureError.LimitExceeded`. A program cannot set the limits yet.

Spruit's .NET packages are licensed under the [MIT licence](https://github.com/pcshrosbree/spruit/blob/main/dotnet/LICENSE).
