# Architecture and packages

> **Status:** design, built in part. The [roadmap](../../ROADMAP.md#where-to-start) says what exists.

Spruit presents each Event Hubs partition as one continuous stream. A *hybrid reader* reads
older events from Capture blobs and recent events from the hub; the point where the two sources
meet is the *seam*. A *partition group* is a set of partitions whose streams Spruit merges into
one.

Spruit has three layers. Only the bottom one, the connector layer, talks to Event Hubs.

```text
Adapters     F# package · Rx · Trill          (.NET)     Arrow record batches (Rust)
             ----------------------------------------------------------------
Core         stream items · partition groups · merge · coordinator · checkpoints
             ----------------------------------------------------------------
Connector    Event Hubs hybrid reader                    (later: Kafka, others)
               ├─ file reader: blob listing, index, Avro decoder
               ├─ live reader: AMQP 1.0
               └─ seam logic: check overlaps and gaps, switch between readers
```

## Layer responsibilities

- **Core** is broker-agnostic. It defines what every event has, a
  position, a time and a body, and passes a connector's event on with all its fields
  ([EVENT-18 and EVENT-19](../../spec/event-model.md#the-cores-event)). It also defines the stream-item union. The union lists
  the kinds of item a stream can yield ([invariant 9](invariants.md)). The core also defines
  partition groups, the merge of a group into one stream, the coordinator interface and the
  checkpoint-store interface.
- **Event Hubs connector** implements the [per-partition hybrid reader](reader.md). It is the
  reference implementation.
- **Adapters** sit on the core and present its streams through other libraries and engines.
  They never talk to a broker. The Arrow adapter needs more of an event than the core knows, to make its
  columns; how it gets that is open (EVENT-19).

The coordinator assigns partition groups to service instances. Its back ends are pluggable. The
first are blob leases and static assignment. A back end using a Kubernetes lease follows later. See
[Coordination and checkpoints](coordination.md).

## The connector interface

The Event Hubs reader is built first, and its boundary with the core stays internal. When a second
connector exists, the connector interface is extracted from the two implementations and published,
and not before ([decision 0007](../decisions/0007-connector-interface-stays-internal.md)).

[Other brokers](other-brokers.md#mixed-broker-groups) explains what the interface must provide
so that a partition group can hold partitions from different brokers.

## Proposed packages

| .NET | Rust | Purpose |
| --- | --- | --- |
| `Spruit.Core` | `spruit-core` | Event type, stream items, groups, merge, interfaces |
| `Spruit.EventHubs` | `spruit-eventhubs` | Hybrid reader for Event Hubs, with or without Capture |
| `Spruit.Coordination.Blobs` | `spruit-coord-blobs` | Ownership and checkpoints on blob storage |
| `Spruit.EventHubs.Testing` | `spruit-eventhubs-testing` | For the tests of programs: the real reader over a simulated service ([decision 0060](../decisions/0060-the-testing-packages-and-their-reach.md)) |
| `Spruit.FSharp` | none | F# API over the C# core |
| `Spruit.FSharp.Testing` | none | F# functions for `Spruit.EventHubs.Testing` |
| `Spruit.Reactive` | none | `IObservable` adapter |
| `Spruit.Trill` | none | Feeds events into [a fork of Trill](https://github.com/pcshrosbree/Trill), a .NET stream-processing engine |
| none | `spruit-arrow` | Arrow record batches for a columnar Rust stream-processing engine built on Arrow |
| to be named | none | Passes Spruit's log events on to `ILogger` ([Telemetry](telemetry.md)) |
| none | to be named | Connects Spruit to `opentelemetry`: metrics, an event's trace context, and links between spans ([Telemetry](telemetry.md)) |
| to be named | none | Registers Spruit with `Microsoft.Extensions.DependencyInjection`, whose registrations other containers, such as Autofac, can take over. Considered for later |
| to be named | none | Makes valid events and histories for AutoFixture. Considered for later |
| to be named | none | Helpers for Moq, NSubstitute and FakeItEasy, if the testing packages leave a need for them. Considered for later |

The .NET packages are described in [.NET and F#](dotnet.md), the Rust crates in [Rust](rust.md).
Whether the Trill adapter and the Arrow adapter live in this repository or each in its engine's
repository is not decided yet ([decision 0002](../decisions/0002-single-repository.md)).
