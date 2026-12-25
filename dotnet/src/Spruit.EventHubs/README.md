# Spruit.EventHubs

Spruit.EventHubs is the [Spruit](https://github.com/pcshrosbree/spruit) package that reads from
Azure Event Hubs. It is designed to read each partition as one continuous stream: old events from
the Capture archive in Azure Storage, recent ones from the hub over AMQP. It switches between the
two sources as often as it needs to. Each switch is called a seam. At each seam, it checks for
continuity; if it cannot prove continuity there, it reports a gap.

**Status: early development.** So far the package reads one Capture file that a program holds in
memory. Nothing in it reads from Azure Storage or from the hub yet.

```csharp
using Spruit.EventHubs;

try
{
    foreach (EventHubsEvent found in CaptureFile.ReadEvents(File.ReadAllBytes(path)))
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

From F#, the same call works: `for found in CaptureFile.ReadEvents(File.ReadAllBytes path) do`.

Decoding keeps its thread busy and never waits. In an asynchronous program, run the whole loop on
another thread if the file is large, for example inside `Task.Run`.

The decoder has limits, so that a damaged or hostile file cannot make it use memory without bound. A
sound file can go over one too, for instance with a very large block. The loop then throws a
`CaptureFormatException` whose `Error` is `CaptureError.LimitExceeded`. A program cannot set the
limits yet.

Spruit's .NET packages are licensed under the [MIT licence](https://github.com/pcshrosbree/spruit/blob/main/dotnet/LICENSE).
