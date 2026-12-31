# .NET and F# design

> *The .NET API is pull-based: `IAsyncEnumerable` of stream items, with event batches whose events have memory of their own; batches in pooled memory are an option. AMQP goes through `Microsoft.Azure.Amqp`, behind a narrow interface. Capture files go through a hand-written Avro decoder. F#, Rx and Trill adapters sit on top, and none of them may break backpressure: a slow consumer must still slow the reader.*

> **Status:** design, built in part. The [roadmap](../../ROADMAP.md#where-to-start) says what exists.
> Coding conventions are in the [contributor guide for .NET](../contributing/dotnet.md); this page
> covers design.

## C# core

- The primary API is pull: `IAsyncEnumerable` of stream items, per partition or per
  [partition group](groups-and-merge.md#partition-groups)
  ([decision 0008](../decisions/0008-pull-based-primary-api.md)). A stream item is an event
  batch, a watermark, a mode change or a gap ([invariant 9](invariants.md)).
- An event batch holds simple records, and each record has memory of its own, body included, so
  a consumer can keep it as long as it likes
  ([decision 0036](../decisions/0036-who-owns-an-events-memory.md)).
- Event batches in pooled memory are an option that the consumer turns on. Event bodies are then
  `ReadOnlyMemory<byte>` slices of the batch buffer, valid until the buffer is given back. The
  public API documentation must say clearly who gives it back, and with which call.
- What the API could look like is in [A sketch of the public API](api.md).
- Target frameworks: see [decision 0005](../decisions/0005-dotnet-sdk-and-targets.md).

## AMQP

- The AMQP library is `Microsoft.Azure.Amqp` 2.7.x, behind a narrow internal transport interface
  ([decision 0018](../decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md)). Four checks
  against a real hub must be cleared before a release contains the live reader. If one of them finds a
  blocker, Spruit reports it upstream and looks for a workaround. AMQP Lite is the fallback. A change
  to it needs all four checks cleared for AMQP Lite, and a new decision record.
- The transport must support:
  - token authentication through CBS, AMQP's claims-based security exchange, with Entra ID
    or SAS tokens;
  - a receiver link filtered by sequence number;
  - the receiver epoch;
  - explicit link credit;
  - last-enqueued-event tracking;
  - the management link for partition properties.
- Hubs of one namespace share an AMQP connection if they were given the same object as their first credential
  and, when they were opened, chose the same transport, the same host, and the same proxy or none. Links are
  multiplexed over that connection ([decision 0101](../decisions/0101-how-spruit-connects.md), point 16).
- An internal part of its own opens the connection, over TCP or WebSockets, and gives the library a transport.
  Over TCP, it is built and not yet exposed. WebSockets are designed and not built (the same record, points 17 to 19).
- A receiver for one partition is built and not yet exposed. It has read from a real hub in [one run on Azure](../../spikes/results/first-read-run.md). Each one has a connection of its own for now, and after a break the read tries to open another one. That has met only the hub of our own tests.
- For a start at the newest event, at a number or at a time, the reader asks the hub over HTTPS how far the partition goes. That is built and not yet exposed. The other way, over AMQP, is designed and not built
  ([decision 0077](../decisions/0077-how-the-reader-asks-the-hub.md)).
- At a jump in the numbers of a live read, the reader normally asks the hub whether it has removed events there, before the next event comes out. That is built and not yet exposed. After such a loss, a read of files and hub can go back to the files. That is built and not yet exposed too
  (decisions [0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md) and [0186](../decisions/0186-the-look-into-the-files-at-a-lost-place.md)).
- If a live read hears nothing for its silence time, the reader asks the hub for its newest event, and normally looks again at its place if that is a later one. That is built and not yet exposed. If this shows that the hub no longer has the read's last event, a read of files and hub can go back to the files. To look into the files because of the silence alone is designed and not built
  ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)).

## Tokens

- The program gives a `TokenCredential` of `Azure.Core`, and a second one if storage needs its own
  ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)).

## Blob access and Avro

- Capture's files are listed and read in parts with `Azure.Storage.Blobs`, behind an internal interface.
  The library's retries are off, and one rule of Spruit's decides about every retry ([decision 0072](../decisions/0072-the-storage-library.md)).
  Spruit asks for version 12.30.2 or later, and switches off the library's logs and traces for the client that it makes
  ([decision 0099](../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md)).
- A hand-written Avro container decoder specialised to the six-field Capture schema. It
  supports the null and deflate codecs ([decision 0012](../decisions/0012-hand-written-avro-decoder.md)).
  A file whose writer schema is not one that Spruit expects stops the read with an error
  ([decision 0035](../decisions/0035-an-unexpected-capture-schema-stops-the-read.md)),
  unless another decoder reads it ([decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).
  How another decoder takes its place is in [The decoder boundary](decoder-boundary.md).

## F# package

`Spruit.FSharp` is an F# API over the C# core. Its design choices, in order of value
([decision 0015](../decisions/0015-fsharp-package-priorities.md)):

1. Stream items as a discriminated union, so the compiler warns when a match leaves gaps
   unhandled. A wildcard case can still ignore them on purpose.
2. Pipe-friendly modules with curried functions, and a union for start position.
3. Units of measure on sequence numbers, offsets and ticks, so they cannot be mixed.
4. A small computation expression for source and group configuration, plus `taskSeq` interop
   for consuming.
5. No custom operators.
6. Type providers are deferred. Capture defines the envelope, so a provider would be more useful for the application's
   payload. Putting configuration in
   a provider needs Azure credentials at compile time. The one good use for a type provider is to
   generate payload types from Schema Registry or a sample Capture blob, in an optional package
   later.

A stream that fails raises the C# exception. One helper runs a handler over a stream and returns a
`Result`, and so does a call that gives a single answer
([decision 0049](../decisions/0049-errors-in-the-fsharp-package.md)).

As in C# and Rust, a program can read [only the events](api.md#read-only-the-events), and supplies a
function for gaps ([decision 0050](../decisions/0050-an-events-read-beside-the-combined-one.md)).

**TaskSeq can change the type of an exception.** In a trial in December 2026 with
`FSharp.Control.TaskSeq` 1.1.1, `taskSeq { for … }` over another stream, `TaskSeq.map`,
`TaskSeq.choose` and `TaskSeq.filter` turned an exception that came after a wait into an
`AggregateException` with the original inside. That was so for a failed read and for a
cancellation. `TaskSeq.takeWhile`, a `for` loop in `task { … }` and .NET's own `Select` passed it on
unchanged.

- **The package does not build its own streams that way,** the read of the events included. Tests
  need a failure and a cancellation that both come after a wait. In the trial, an `IOException`
  raised at once was not wrapped, so that case alone would not show the fault.
- **The helper undoes it** before it looks whether it knows the failure
  ([decision 0051](../decisions/0051-the-fsharp-helper-looks-inside-an-aggregateexception.md)).
- **A program that puts one of the first four in between and has its own loop** can get a failure or
  a cancellation inside an `AggregateException`. Its catch of an `IOException` or of a cancellation
  then does not match. Decision 0051 shows what such a program can do.
- **Reading a stream inside `taskSeq`** (decision 0015, item 4) has three risks with TaskSeq 1.1.1:
  wrapped exceptions, repeated items, and lost items or a read that does not finish. The package's
  documentation is to name them.

**TaskSeq does not report that it repeats or loses an item.** A second trial that month read a simulated
stream of three items, in Debug and Release builds with six .NET SDKs. In Spruit, one item can be a
whole batch of events.

- **An item comes twice.** `TaskSeq.map`, `filter`, `choose` and `takeWhile` repeated the last item
  when the stream's last answer (its end, an error or a cancellation) came at once and its
  `DisposeAsync` had to wait. `taskSeq { for … }` can do it too. `TaskSeq.take` repeated the last item
  it took whenever `DisposeAsync` had to wait. It leaves the read early, and leaving a read
  [includes its clean-up](api.md#stop), which can take time.
- **Items are lost, or the read does not finish.** In Debug builds with the SDKs 10.0.401 to 10.0.403,
  a program's own `taskSeq { for … }` gave no items if the stream or the loop's body waited before the
  `yield`. If the last answer had to wait, the read did not finish while the trial ran. A `for` loop
  over a stream in `task { … }` ended the process. TaskSeq's
  [#505](https://github.com/fsprojects/FSharp.Control.TaskSeq/issues/505) explains both faults.
- **What needs no TaskSeq:** a loop by hand in `task { … }`, with `while!` over the stream's
  enumerator, also after .NET's own `Select`, `Where` or `Take`. It gave the right items in every
  build. A `for` loop over a stream in `task { … }` is not part of F#: the TaskSeq package adds it.
- **The package's tests** are to check, for each of its functions, the exact items and how the read
  finishes, in Debug and Release: items and last answers at once and after a wait, all three endings,
  a `DisposeAsync` that waits, and an early stop.

## Rx and Trill

- Rx has no backpressure, and catching up from the files would flood it. `Spruit.Reactive` pushes
  batches and calls `OnNext` synchronously from the reader loop. The reader waits for each call
  to return, so a slow subscriber stalls the reader ([invariant 13](invariants.md)).
- Existing F# Rx builders work unchanged once `IObservable` is exposed.
- `Spruit.Trill` targets the Trill fork at
  [github.com/pcshrosbree/Trill](https://github.com/pcshrosbree/Trill). Trill is a stream
  processing engine. The planned adapter feeds it events through the fork's existing ingress,
  and converts watermarks into punctuations, Trill's progress markers. For a merged stream both the
  events' times and the punctuations are then release times
  ([invariants 10 and 11](invariants.md)). The fork has no columnar ingress
  today, so handing Trill columnar batches directly depends on the fork gaining one.
- Whether the fork keeps Trill's partitioned streams with per-key low watermarks is still to be
  confirmed. If it does, Event Hubs partitions map onto those partitioned streams.
- For Trill, an alternative to Spruit's own merge is to send each partition's events and
  punctuations to Trill separately and let the engine merge them. See
  [Partition groups and merge](groups-and-merge.md#merge).
