# Design

These pages describe how Spruit is meant to work and why. They are the design, not the
specification. The first spikes run against real Capture files and a real hub. After them,
these pages seed the [specification](../../spec/README.md), which sets out the exact rules both
implementations must follow.

## Rule: invariants are design decisions

[Core model and invariants](invariants.md) lists the rules everything else follows from. Each
one is a design decision. Changing an invariant, or working around one, needs the maintainer's
agreement and a [decision record](../decisions/README.md); it is never an implementation
detail. Cite an invariant by its number, which never changes.

## Pages

| Page | What it is for |
| --- | --- |
| [Overview](overview.md) | The goal, why the library is worth building, and what is in and out of scope |
| [Core model and invariants](invariants.md) | The 14 numbered rules the rest of the design follows from |
| [Architecture and packages](architecture.md) | The three layers, the planned packages and crates, and the rule on the connector interface |
| [The per-partition hybrid reader](reader.md) | The reader's states, attaching, seeking, archive mode, switching between sources, fidelity, and the situations it must handle |
| [Partition groups and merge](groups-and-merge.md) | How partitions are grouped, how a group is merged into one deterministic stream, and the stall policy |
| [Coordination and checkpoints](coordination.md) | How groups are assigned to service instances, fencing, and how checkpoints are stored and committed |
| [Other brokers](other-brokers.md) | What generalises beyond Event Hubs, mixed-broker groups and chained sources |
| [Platform facts](platform-facts.md) | The verified Event Hubs and Capture facts the design relies on, with sources, and the Avro record schema |
| [.NET and F#](dotnet.md) | Design notes for the C# core, the AMQP transport, blob access, the F# package, Rx and Trill |
| [Rust](rust.md) | Design notes for the Rust crates: runtime, transport, columnar output and API |
| [Performance](performance.md) | Where speed comes from, and what is measured first |
| [Testing strategy](testing-strategy.md) | Which parts of the design need testing, and why |

## Related

- [Decision records](../decisions/README.md): settled choices, with the reasoning behind each.
  Decisions 0007 onward record the choices these pages rely on.
- [Contributor guides](../contributing/): coding, testing and documentation conventions.

Questions the design leaves open, such as the exact AMQP filter for an inclusive start, are
tracked as issues. When one is answered, the answer goes into these pages, the specification or
a decision record.
