# Roadmap

> **TL;DR:** Spruit has a design and no reader yet. The work comes in five stages: spikes
> against real Capture files and a real hub, a written specification with golden test data, the
> per-partition reader in .NET and Rust, then groups, merging and coordination, then the .NET
> adapters. The spikes come first: one of them decides whether the library is worth building,
> and the specification depends on what they find.

[Spruit](README.md) is a client library for .NET and Rust that will present each Azure Event
Hubs partition as one continuous stream, reading old events from Event Hubs Capture blobs and
recent ones from the hub over AMQP.

Each stage will be tracked as a milestone on GitHub, and each piece of work as an issue. This
page changes by pull request, like the rest of the repository.

## 1. Spikes

Spikes are short experiments against the real service. Each answers questions the design
leaves open, collected in [Platform facts](docs/design/platform-facts.md), the
[reader design](docs/design/reader.md) and the decision records, and its results become
issues, test data or decision records. All four need an Event Hubs namespace; A and B also need
Capture writing to a storage account. A, B and C can share one Standard namespace; B also needs
a Premium namespace for a few hours.

- **A. Capture files.** Read real Capture blobs: the exact formats of `EnqueuedTimeUtc` and
  `Offset`, how non-binary AMQP bodies are serialised, how a blob's name relates to the times of
  its events, whether consecutive blobs can overlap, how a custom name format that does not
  sort by time can be searched, and whether one ranged read of a blob's start yields its first
  record. It also chooses the blob access library for each language
  ([decision 0012](docs/decisions/0012-hand-written-avro-decoder.md),
  [decision 0011](docs/decisions/0011-rust-runtime-and-credentials.md)).
- **B. Throughput.** Compare reading a range of events from blobs with reading it from the hub,
  on the Standard and Premium tiers ([Performance](docs/design/performance.md)). This is the
  gate: Spruit exists because blob reads should be much faster, and if they are not, the rest
  of the library is not worth building. The pass mark is fixed before measuring, on one
  partition of a Premium hub with decoding included. Blob reads at 5 or more times the events
  per second of a tuned receiver from the official Event Hubs SDK, reading the same events,
  mean go; below 2 times means stop; a result in between goes to the maintainers to decide.
  Before measuring either path, the spike records the SDK, its version and the receiver's
  settings.
- **C. Seam behaviour.** What the hub returns for an inclusive start at a position it no longer
  retains; whether management requests take a receiver slot in a consumer group; whether
  sequence numbers skip, as seen in production; and whether enqueued time can go backwards
  within a partition ([Groups and merge](docs/design/groups-and-merge.md)).
- **D. The AMQP libraries.** For .NET, the checks in
  [decision 0018](docs/decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md), which
  decide whether that record is accepted. For Rust, a short receive loop on `fe2o3-amqp` that
  renews its CBS token against the real hub, to settle how mature that library's CBS support
  is ([decision 0010](docs/decisions/0010-amqp-transport.md)) before the specification and
  stage 3 depend on it.

The behaviour of the seam check after a forced geo-replication promotion needs a Premium
namespace with geo-replication; it will be tracked as its own issue rather than as part of
these spikes.

**Done when** spike B has a result, and every other question above has an answer on record or
an issue that says why it cannot be answered yet.

## 2. Specification and golden data

Write [`spec/`](spec/README.md) for one partition: the event model, the stream items and the
rules for switching between archive and live. Fill [`testdata/`](testdata/README.md) with
Capture blobs, recorded AMQP messages and the item streams both implementations must produce.

**Done when** the specification covers one partition end to end and every rule in it has golden
data. This first specification comes before any implementation; from stage 3 on, a change to
`spec/` or `testdata/` lands with both implementations in the same pull request.

## 3. The per-partition reader

Built in .NET and Rust side by side, from the same specification and the same golden data
([reader design](docs/design/reader.md)):

- the Avro decoder ([decision 0012](docs/decisions/0012-hand-written-avro-decoder.md)); in
  Rust it decodes straight into Arrow arrays
  ([decision 0009](docs/decisions/0009-rust-output-is-columnar.md));
- blob listing, indexing and seeking;
- the AMQP transport in each language;
- the hybrid reader: archive mode, live mode, the checks at each switch, and noticing a live
  link that has stalled while Capture keeps writing;
- fake sources and a test harness.

**Done when** both kinds of test in [the testing guide](docs/contributing/testing.md) pass:
cross-implementation tests, in which the .NET and Rust readers produce identical item streams
from the same inputs, and differential fidelity tests, in which the same range read from blobs
and from the hub gives identical events ([invariants](docs/design/invariants.md)).

## 4. Groups, merging and coordination

Add the merge rules to the specification, with their golden data. Then build partition groups,
the merge and its watermarks ([Groups and merge](docs/design/groups-and-merge.md)), and
ownership and checkpoints across instances ([Coordination](docs/design/coordination.md)).

## 5. .NET adapters

F#, Reactive Extensions (Rx) and Trill, a streaming query engine
([decision 0015](docs/decisions/0015-fsharp-package-priorities.md)). In Rust, Arrow output
comes with the reader in stage 3.

## Where to start

Spikes A and B, on one setup: B decides whether to go on, and everything after it depends on
what real Capture files contain. Spikes C and D can follow on the same namespace. Work that needs
no Azure can start alongside them: a prototype Avro decoder, tested against Capture-shaped
files made with a general Avro library, to inform the specification, and the outline of the
specification itself.
[CONTRIBUTING.md](CONTRIBUTING.md) says how to set up and how changes are made.
