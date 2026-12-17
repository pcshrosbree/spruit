# Architecture and packages

> **Status:** design; not implemented yet.

Spruit presents each Event Hubs partition as one continuous stream. A *hybrid reader* reads
older events from Capture blobs and recent events from the hub; the point where the two sources
meet is the *seam*. A *partition group* is a set of partitions whose streams Spruit merges into
one.

Spruit has three layers. Only the bottom one knows about Event Hubs.

```text
Adapters     F# package · Rx · Trill          (.NET)     Arrow / Ferrill   (Rust)
             ----------------------------------------------------------------
Core         stream items · partition groups · merge · coordinator · checkpoints
             ----------------------------------------------------------------
Connector    Event Hubs hybrid reader                    (later: Kafka, others)
               ├─ archive reader: blob listing, index, Avro decoder
               ├─ live reader: AMQP 1.0
               └─ seam logic: check overlaps and gaps, switch between readers
```

## Layer responsibilities

- **Core** is broker-agnostic. It defines the event type, the stream-item union, partition
  groups, the merge, the coordinator interface and the checkpoint-store interface.
- **Event Hubs connector** implements the [per-partition hybrid reader](reader.md). It is the
  reference implementation.
- **Adapters** sit on the core and never see a broker.

The coordinator's back ends are pluggable. The first are blob leases and static assignment; a
Kubernetes lease follows later. See [Coordination and checkpoints](coordination.md).

## The connector interface

The Event Hubs reader is built first, and its boundary with the core stays internal. Only when
a second connector exists is the connector interface extracted from the two implementations
and published ([decision 0007](../decisions/0007-connector-interface-stays-internal.md)).

[Other brokers](other-brokers.md#mixed-broker-groups) explains what the interface must provide
so that a partition group can hold partitions from different brokers.

## Proposed packages

| .NET | Rust | Purpose |
| --- | --- | --- |
| `Spruit.Core` | `spruit-core` | Event type, stream items, groups, merge, interfaces |
| `Spruit.EventHubs` | `spruit-eventhubs` | Hybrid reader for Event Hubs with Capture |
| `Spruit.Coordination.Blobs` | `spruit-coord-blobs` | Ownership and checkpoints on blob storage |
| `Spruit.FSharp` | none | F# surface over the C# core |
| `Spruit.Reactive` | none | `IObservable` adapter |
| `Spruit.Trill` | none | Ingress into the Trill fork at [github.com/pcshrosbree/Trill](https://github.com/pcshrosbree/Trill) |
| none | `spruit-arrow` | Arrow record batches for Ferrill, a columnar Rust stream-processing engine on Arrow (separate project) |

The .NET packages are described in [.NET and F#](dotnet.md), the Rust crates in
[Rust](rust.md). Whether the Trill and Ferrill adapters live in this repository or beside the
code they depend on is not decided yet ([decision 0002](../decisions/0002-single-repository.md)).
