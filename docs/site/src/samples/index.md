# Samples

> *Each sample is a small program, or a test, for one task, in C#, F# and Rust. You can run them now: they read a Capture file from a local disk, and the three files that they need are in the repository. CI runs them all, and compares what a program prints with its page. A list at the end names the samples that are planned, and what each waits for.*

## Samples that you can run

| Task | What it shows | Compared with |
| --- | --- | --- |
| [Print the events of a file](read-file.md) | The shortest program that reads a Capture file | Apache Avro |
| [Read bodies as JSON](read-json-bodies.md) | A body, an empty body, and no body at all | |
| [Read properties and fields](read-properties.md) | The sender's properties with their types, and the fields of the message | Apache Avro |
| [Keep the good events of a damaged file](keep-good-events.md) | The events before the first fault, and what the fault is | Apache Avro |
| [Read in an asynchronous program](read-on-another-thread.md) | The asynchronous call in .NET, and another thread in Rust | |
| [Tell errors apart](tell-errors-apart.md) | A damaged file, one that Spruit doesn't read, an event that it can't use, and a fault of the disk | |
| [Test your own handler](test-your-handler.md) | A test that gives your code the events of a small file, without Azure | |

A Capture file is an [Avro](https://avro.apache.org/) file, so three pages also show the task without Spruit, with Apache's Avro library.

Two more programs, one in C# and one in Rust, also read a Capture file. They print the sender's number of each event that has a valid one in [Spruit's format](../../../../spec/envelopes.md). They are in the READMEs of [`Spruit.Envelopes`](../../../../dotnet/src/Spruit.Envelopes/README.md) and [`spruit-envelopes`](../../../../rust/crates/spruit-envelopes/README.md). Both use a fourth file, `numbered.avro`.

Each sample is kept short, and leaves out what a program needs when people rely on it. [From a sample to production](production.md) says what that is. [Act on events safely](act-safely.md) shows how to guard against a second payment, and how to say that a result may be incomplete.

## The files that they read

They are in [`testdata/samples/`](../../../../testdata/samples/README.md), with invented events of a greenhouse:

- **`readings.avro`** has six events, in two blocks. An Avro file stores its records in blocks.
- **`readings-cut.avro`** is the same file, cut off in its second block, as after a download that stopped too early.
- **`readings-many-notes.avro`** has the same events, and more entries in its header than Spruit takes.

You can also give the programs a Capture file of your own. The one that reads JSON expects bodies like those of the greenhouse. The test always reads `readings.avro`.

## Run a sample

No packages are published yet, so build from the source. Clone [the repository](https://github.com/pcshrosbree/spruit), and use the command on the sample's page in its root folder. For .NET, install the SDK that `global.json` names and the .NET 10 runtime; for Rust, `rustup` installs the right toolchain by itself.

F# uses the .NET library as C# does.

## Planned samples

Each of them waits for a part of Spruit. The [roadmap](../../../../ROADMAP.md) has the order of the parts.

| Task | Waits for |
| --- | --- |
| Read a partition from its oldest event, from a number or from a time | A public reader of a partition |
| Ask how far back the history goes | A public reader of a partition |
| Decide what to do at a gap, and see why a missing number is not always one | A public reader of a partition |
| Go on with a partition where a program stopped | A public reader of a partition, and checkpoints |
| Sign in with an identity | Reading from storage |
| Go from the files to live events | The live reader and the checked switch |
| Handle a Capture that stalls, or a hub that has dropped events | The live reader and the checked switch |
| Run a service in several copies, event by event or in batches | Coordination and a checkpoint store |
| Merge partitions of several hubs, one of which goes quiet | Partition groups and the merge |
| Watch a reader with metrics and traces | Telemetry |
| Test a gap, a switch or an outage without Azure | The testing packages |
| Use mocks in a unit test | The public types of the reader |
| Process a stream with Reactive Extensions (.NET) | The adapter for Reactive Extensions |
| Process a stream with Trill (.NET) | The adapter for Trill |
| Turn events into Arrow record batches (Rust) | The Arrow adapter |
| Show history and then live events on a web page, with SignalR (.NET) | The live reader and the checked switch, and the testing packages |

Two more depend on packages that are only being considered: test events made with AutoFixture, and dependency injection, both for .NET.

### A larger sample, in four stages

A service for a shop's orders is to show how to avoid charging an order twice, and how to say that events may be missing. It is planned in C# and Rust, with its central parts in F# too. The planned tests stop it after a payment and before the save of the result, for example, or let Capture stall in Spruit's simulation.

| Stage | Waits for |
| --- | --- |
| One process that handles old events, and saves each result together with the order's key | A public reader of a partition, checkpoints, and a simulation that can leave out a file |
| Live events, sign-in with an identity, and a clean stop | The live reader and the checked switch |
| Metrics, and an alarm when nothing comes | Telemetry |
| Several copies that share the work and take over from each other | Coordination |
