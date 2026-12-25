# 0023. Naming rules for the public interface

- **Status:** Superseded in part by [0078](0078-files-in-place-of-archive.md)
- **Date:** 2026-12-19
- **Deciders:** Peter Shrosbree
- **Issue:** [#29](https://github.com/pcshrosbree/spruit/issues/29)

## Context

Spruit's public interface is not named yet. Before it is, three rules for its names were proposed in
[a comment on #29](https://github.com/pcshrosbree/spruit/issues/29#issuecomment-7832095994), so that the names
chosen later are checked against rules agreed in advance rather than argued one by one.

On 19 December 2026 two searches of `dotnet/`, `rust/`, `spec/`, `docs/design/` and `docs/decisions/` looked
for a declared type whose name contains `Spruit`, and for one named bare `Stream`. Neither found a match:

```sh
git grep -n -E '((class|struct|record|interface|enum|type|trait|module)\s+|delegate\s+\S+\s+)\w*Spruit\w*' -- dotnet rust spec docs/design docs/decisions
git grep -n -E '((class|struct|record|interface|enum|type|trait)\s+|delegate\s+\S+\s+)Stream\b' -- dotnet rust spec docs/design docs/decisions
```

The searches look for those declaration forms only. The third rule was checked by reading the names the design
and the records propose:

- The packages in [Architecture](../design/architecture.md#proposed-packages) name the Event Hubs connector
  (`Spruit.EventHubs`, `spruit-eventhubs`) and the storage that holds checkpoints (`Spruit.Coordination.Blobs`,
  `spruit-coord-blobs`), not the source that fed a stream.
- [Decision 0019](0019-event-fidelity-across-capture-and-the-hub.md), proposed, names the core's origin values
  *archive* and *live*, and puts "Capture", "AMQP" and the AMQP native view on the Event Hubs connector's own
  surface. That is the connector, where the third rule lets protocol words stay.

## Decision

These rules apply to the public types and public names in the published packages of both languages, .NET and
Rust:

1. **No public type carries the brand name.** Package and namespace names keep it, such as `Spruit.Core` and
   `spruit-core`. In .NET, a type with the same name as its namespace also causes ambiguous
   references, and the .NET framework design guidelines advise against it.
2. **No public type is named bare `Stream`.** In .NET it would collide with `System.IO.Stream`, and it would be
   confused with the `Stream` that the Rust interface returns ([decision 0008](0008-pull-based-primary-api.md)).
3. **No public name outside the Event Hubs connector says which source fed the stream.** Protocol words, such as AMQP message or frame and Avro
   block or record, belong inside the Event Hubs connector, where they are exact. The public interface uses role
   words: archive, live, event, partition, group. This follows [Architecture](../design/architecture.md): only
   the connector layer knows about Event Hubs. The Event Hubs connector's own surface, in `Spruit.EventHubs` and
   `spruit-eventhubs`, may use protocol words where they are exact; the core and the adapters may not.

This record chooses no name. Choosing the names belongs to the interface design. The comment on #29 gives
`PartitionStream`, `GroupStream` and `IEventStream` as an illustration of names that meet all three rules; they
are an illustration only, not a choice.

## Consequences

- A name proposed for the public interface can be checked against three short rules, and a reviewer can point to
  this record instead of arguing taste.
- The connector keeps exact protocol names inside it, where they help.
- Package and namespace names keep the brand, so a user can still find Spruit's types by their namespace.
- Changing these rules follows [decision 0001](0001-record-decisions.md): a new record that supersedes this one.

## References

- [Decision 0007](0007-connector-interface-stays-internal.md): the interface between the core and the
  connector stays internal until a second connector exists. This record's allowance for protocol words covers
  the Event Hubs connector's own public surface, a separate matter.
- [Decision 0008](0008-pull-based-primary-api.md): the pull-based interface, whose Rust form returns a `Stream`.
- [The .NET coding conventions](../contributing/dotnet.md) and [the Rust coding conventions](../contributing/rust.md)
  point here.
