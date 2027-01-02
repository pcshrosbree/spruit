![Spruit: multiple sources, one continuous stream. Event Hubs Capture and a live feed join into one stream.](https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/social/spruit-linkedin-cover-1128x191.png)

[![CI](https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml)
[![Documentation](https://img.shields.io/badge/docs-site-17625A)](https://pcshrosbree.github.io/spruit/)
[![.NET 10 and 11](https://img.shields.io/badge/.NET-10%20%7C%2011-885037?logo=dotnet)](https://github.com/pcshrosbree/spruit/blob/main/docs/decisions/0005-dotnet-sdk-and-targets.md)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-17625A)](#licence)

# Spruit.EventHubs

**Read an Azure Event Hubs Capture file: one block at a time, from a disk or from memory.**

> **Early development, and not on NuGet yet.** Nothing that a program can use reads from Azure Storage or from the hub yet. A first version of both is built inside, and [not yet exposed](#what-is-coming).

An event hub keeps its events for a limited time. With Event Hubs Capture switched on, those that it saves live on in files in
Azure Storage, for as long as you keep the files. The newest events may be in the hub alone. So a program that needs both has two
sources to read, and a join between them to get right. [Spruit](https://pcshrosbree.github.io/spruit/) is being built to be that join: one
continuous stream for each partition. This package starts with the files.

## What you can do with it today

- **Get events, not Avro records.** Each has a sequence number and a time in UTC. If they are there, you also get its body, its partition key,
  the fields of its message, such as an id, and its properties and annotations with the types that Capture kept. `Dropped` names the
  keys whose values were lost, if Spruit can tell. For one property, `FindProperty` says whether it is there, absent, or was dropped.
- **Loop over them in C# or F#.** In C#, use `foreach`, or `await foreach` if your thread has to stay free while it waits for the disk. In F#,
  use `for found in CaptureFile.ReadEventsFromFile path do`.
- **Keep what is good in a damaged file.** The events that Spruit can read before the fault come first. Then a `CaptureFormatException`
  says what is wrong, with the sequence number of the last event that you got, if there was one.
- **Read a local file that is larger than the memory.** Spruit decodes one block at a time. A file that you have in memory works too, with
  `CaptureFile.ReadEvents`.
- **Test your own code without Azure.** A small Capture file with invented events is enough.

## Try it

Until the first release, build the package from its source. You need the .NET 11 SDK. In an empty folder:

```sh
git clone --depth 1 https://github.com/pcshrosbree/spruit
dotnet new console --output readings
dotnet add readings reference spruit/dotnet/src/Spruit.EventHubs
```

Put this into `readings/Program.cs`:

```csharp
using Spruit.EventHubs;

// If Spruit finds a fault in the file, the loop throws a CaptureFormatException.
// The events that it could read before are printed already.
foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(args[0]))
{
    Console.WriteLine($"{found.SequenceNumber} {found.EnqueuedTime:O}");
}
```

Then run it with a small file of invented events, which came with the source:

```sh
dotnet run --project readings -- spruit/testdata/samples/readings.avro
```

It prints:

```text
101 2026-12-17T22:21:14.1230000+00:00
102 2026-12-17T22:21:15.1230000+00:00
103 2026-12-17T22:21:16.1230000+00:00
104 2026-12-17T22:21:17.1230000+00:00
107 2026-12-17T22:21:20.1230000+00:00
108 2026-12-17T22:21:21.1230000+00:00
```

The numbers rise, but not always by one. A missing number alone doesn't mean that an event was lost.

**More to run:** [seven samples](https://pcshrosbree.github.io/spruit/samples/) in C# and F#, for JSON bodies, properties, damaged files,
errors, asynchronous programs and tests.

## What is coming

- **A partition as one stream,** from the oldest Capture file that is there to the newest event, with one checkpoint for both
  sources.
- **A check at every switch between the files and the hub.** Spruit looks for the last event that it gave you in the other source. If it can't
  establish that nothing is missing, it stays with the source that it has, or puts a *gap item* into the stream before it goes on, or ends
  the read with an error. Some losses can't be noticed.
- **A start where you want it:** the oldest event, only new events, a time, a sequence number, an offset or a checkpoint.
- **An identifier and a counter in each event,** for a program that has to know whether an event is missing or came twice. We plan that
  Spruit writes both when it sends, and checks them when it reads. So far, [Spruit.Envelopes](https://github.com/pcshrosbree/spruit/tree/main/dotnet/src/Spruit.Envelopes)
  reads them, and numbers the events that a program sends with a client of its own.

**Built, not yet exposed:** some parts of the reader are in this package already, with tests, and no program can call them yet. There is code that

- reads a partition's files one after the other from memory, from each kind of start and from a checkpoint;
- signs in to Azure Storage, lists a partition's files, and reads them one after the other, from the same places;
- makes an event from the bytes of a live message;
- asks a hub over HTTPS how far a partition goes, and reads the answer;
- opens an encrypted connection to a hub, with AMQP on it;
- gets a token for the hub from your credential, hands it to the hub on that connection, and renews it in time;
- receives the messages of one partition from a hub, makes events of them, and tries to open the hub again after a break;
- goes on from the files to the hub in one stream. Such a read can start at the earliest event, at a sequence number, at a time, at or after an offset, at the newest event, or from a checkpoint. Before it goes on, it looks in the hub for the last event of the files,
  and it can look for new files if the hub doesn't have it. If the hub no longer has the read's last event later on, it can go back to the files;
- gives the place behind each batch of events, from which a later read can go on. Before its first event, a read can say where a later one would begin.

No program can read from storage or from a hub,
since no public call leads there.

The [roadmap](https://github.com/pcshrosbree/spruit/blob/main/ROADMAP.md#where-to-start) shows how far each part is. What the reader will promise,
and what it can't, is in [What Spruit promises about delivery](https://pcshrosbree.github.io/spruit/guide/delivery.html).

## Good to know

- **Keep the file unchanged while a loop runs.** Spruit notices only some changes. Others can go unnoticed, or look like damage.
- **A file that was cut off exactly between two blocks looks whole.** And one file can't tell you whether events are missing before or after
  it.
- **Keep secrets out of the file's path and its folders.** An exception can show the path. Spruit removes what looks like a secret, but can't
  find every one.
- **`ReadEventsFromFile` blocks its thread,** and decoding keeps it busy. In an asynchronous program, use `ReadEventsFromFileAsync`. It waits
  for the disk without your thread, five minutes for each step unless you set another limit.
- **Limit the memory of a program that reads files from others.** A crafted file of less than 1 MB can need almost 2 GB. If memory runs
  out, the loop throws an `OutOfMemoryException`, or the system ends the process.
- **The package brings Microsoft's libraries for storage and for AMQP,** also if you read only local files. With what they need, these are 21
  packages on .NET 10 and 13 on .NET 11, Spruit's own not counted. Nothing public uses them yet.

[All the limits, and what happens at each](https://pcshrosbree.github.io/spruit/guide/limits.html)

## Help and feedback

- [Documentation](https://pcshrosbree.github.io/spruit/) and [API reference](https://pcshrosbree.github.io/spruit/api/)
- [Questions and faults](https://github.com/pcshrosbree/spruit/issues), and [how to contribute](https://github.com/pcshrosbree/spruit/blob/main/CONTRIBUTING.md)
- [Report a vulnerability in private](https://github.com/pcshrosbree/spruit/blob/main/SECURITY.md)
- [Changes](https://github.com/pcshrosbree/spruit/blob/main/dotnet/CHANGELOG.md)
- For Rust, there is [spruit-eventhubs](https://github.com/pcshrosbree/spruit/tree/main/rust/crates/spruit-eventhubs).

## Licence

Spruit's .NET packages are licensed under the [MIT licence](https://github.com/pcshrosbree/spruit/blob/main/dotnet/LICENSE).
