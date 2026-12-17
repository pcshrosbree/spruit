# .NET and F# design

> **TL;DR:** The .NET API is pull-based, with `IAsyncEnumerable` of stream items over pooled batch memory. AMQP goes through AMQP Lite behind a narrow interface, and Capture files through a hand-written Avro decoder. F#, Rx and Trill adapters sit on top, and none of them may break backpressure.

> **Status:** design; not implemented yet. Coding conventions are in the
> [contributor guide for .NET](../contributing/dotnet.md); this page covers design.

## C# core

- The primary API is pull: `IAsyncEnumerable` of stream items, per partition or per
  [partition group](groups-and-merge.md#partition-groups)
  ([decision 0008](../decisions/0008-pull-based-primary-api.md)). A stream item is one of an
  event batch, a watermark, a mode change or a gap ([invariant 9](invariants.md)).
- Event batches own pooled memory. Bodies are `ReadOnlyMemory<byte>` slices of the batch
  buffer. The public API documentation must say clearly how long a body stays valid.
- Target frameworks: see [decision 0005](../decisions/0005-dotnet-sdk-and-targets.md).

## AMQP

- Use AMQP Lite directly, behind a narrow internal transport interface
  ([decision 0010](../decisions/0010-amqp-transport.md)). `Microsoft.Azure.Amqp` is the
  alternative; whether it would serve better is still open.
- Required from the transport:
  - token authentication through CBS, AMQP's claims-based security exchange, with Entra ID
    or SAS tokens;
  - a receiver link filtered by sequence number;
  - the receiver epoch;
  - explicit link credit;
  - last-enqueued-event tracking;
  - the management link for partition properties.
- One connection per namespace, with links multiplexed over it.

## Blob access and Avro

- Ranged downloads, through either `Azure.Storage.Blobs` or plain HTTP. The choice between them
  is open, and is decided in the spike.
- A hand-written Avro container decoder specialised to the six-field schema. It compares the
  writer schema in the file header with that schema, and falls back to a generic Avro library
  if they differ. It supports the null and deflate codecs
  ([decision 0012](../decisions/0012-hand-written-avro-decoder.md)).

## F# package

`Spruit.FSharp` is an F# surface over the C# core. In order of value
([decision 0015](../decisions/0015-fsharp-package-priorities.md)):

1. Stream items as a discriminated union, so exhaustive matching forces callers to handle
   gaps.
2. Pipe-friendly modules with curried functions, and a union for start position.
3. Units of measure on sequence numbers, offsets and ticks, so they cannot be mixed.
4. A small computation expression for source and group configuration, plus `taskSeq` interop
   for consuming.
5. No custom operators.
6. Type providers are deferred. The envelope schema never changes, and putting configuration in
   a provider needs Azure credentials at compile time. The one good fit is the payload, with
   its types generated from Schema Registry or a sample Capture blob, in an optional package
   later.

## Rx and Trill

- Rx has no backpressure, and archive catch-up would flood it. `Spruit.Reactive` pushes
  batches and calls `OnNext` synchronously from the reader loop, so a slow subscriber stalls
  the reader ([invariant 13](invariants.md)).
- Existing F# Rx builders work unchanged once `IObservable` is exposed.
- `Spruit.Trill` hands columnar batches directly to Trill, a stream processing engine, and
  converts watermarks into punctuations, Trill's progress markers. The target is the Trill fork
  at [github.com/pcshrosbree/Trill](https://github.com/pcshrosbree/Trill).
- Whether the fork keeps Trill's partitioned streams with per-key low watermarks is still to be
  confirmed. If it does, Event Hubs partitions map onto them.
- For Trill, an alternative to Spruit's own merge is to send each partition's events and
  punctuations to Trill separately and let the engine merge them. See
  [Partition groups and merge](groups-and-merge.md#merge).
