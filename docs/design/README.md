# Design

Spruit is designed to read each Azure Event Hubs partition as one continuous stream. These
pages describe how it is meant to work and why. They are the design, not the specification.

The first spikes are early experiments against real Capture files and a real hub. After them,
these pages become the starting point of the [specification](../../spec/README.md), which
sets out the exact rules that both implementations, .NET and Rust, must follow.

## Rule: invariants are design decisions

[Core model and invariants](invariants.md) lists the rules everything else follows from. Each
one is a design decision. Changing an invariant, or working around one, needs the maintainer's
agreement and a [decision record](../decisions/README.md). An invariant is never an
implementation detail. Cite an invariant by its number, which never changes.

## Pages

| Page | What it is for |
| --- | --- |
| [Overview](overview.md) | The goal, why the library is worth building, and what is in and out of scope |
| [Why Spruit](why-spruit.md) | What Spruit will add beside Microsoft's client library, what it does not do, and what only one of the two offers |
| [The same tasks with both libraries](side-by-side.md) | Two tasks in C#, F# and Rust, with the Azure SDK and with Spruit |
| [Core model and invariants](invariants.md) | The 14 numbered rules the rest of the design follows from |
| [Architecture and packages](architecture.md) | The three layers, the planned packages and crates, and the rule on the connector interface |
| [A sketch of the public API](api.md) | How a program would use Spruit in .NET and in Rust, side by side, for discussion: no name is final. What a program sees when a read fails, how it reads one Capture file, and how several workers share a stream |
| [The per-partition hybrid reader](reader.md) | The reader's states and the situations it must handle. How it attaches, seeks, reads Capture blobs in files mode and switches between the files and the live hub. How it meets invariant 8 when it reads the same event from either source (fidelity) |
| [The decoder boundary](decoder-boundary.md) | How the file reader calls its Capture file decoder, so that another decoder can take the place of Spruit's own, and what Spruit can and cannot check then |
| [Partition groups and merge](groups-and-merge.md) | How partitions are grouped and how the streams in each group are merged into one stream, in an order that is deterministic unless the group carries on through a stall. The stall policy: what a group does when one of its sources stalls |
| [Coordination and checkpoints](coordination.md) | How groups are assigned to service instances, how stale owners are fenced off, and how checkpoints are stored and committed |
| [Other brokers](other-brokers.md) | Which parts of the design carry over to other brokers. Groups that mix brokers, and chained sources: history from one backend, then the rest from another |
| [Research: a Kafka facade](kafka-facade.md) | Whether Kafka clients could read events through Spruit, what exists already, and how an event would map to a Kafka record. Not planned for the first release |
| [Platform facts](platform-facts.md) | The verified Event Hubs and Capture facts the design relies on, with sources, and the Avro record schema |
| [Known limitations and platform issues](known-limitations.md) | The Event Hubs and Capture behaviours seen in the spikes that limit what Spruit can deliver, and what its design proposes for each |
| [.NET and F#](dotnet.md) | Design notes for the C# core, the AMQP transport, blob access, the F# package, Rx and Trill (a stream-processing engine) |
| [Rust](rust.md) | Design notes for the Rust crates: runtime, transport, events and their memory, optional Arrow output, and API |
| [Performance](performance.md) | What has been measured so far, and the techniques planned to make reads faster |
| [Telemetry](telemetry.md) | What the reader reports to operators as metrics, log events and spans, under which names, and how the cost is measured |
| [Security model](security-model.md) | What Spruit trusts, what it promises and what is left to the program, with what is built, what is design and what is not settled |
| [Testing a program that uses Spruit](testing-programs.md) | How a program's author will test it without Azure: a history, a schedule for Capture and a start time, read by the real reader over a simulated service |
| [Testing strategy](testing-strategy.md) | Which parts of the design need testing, and why |

## Related

- [Decision records](../decisions/README.md): settled choices, with the reasoning behind each.
  Decisions 0007 onward record the choices these pages rely on.
- [Contributor guides](../contributing/): coding, testing and documentation conventions.

Questions the design leaves open will be tracked as
[issues](https://github.com/pcshrosbree/spruit/issues). One example is the exact AMQP filter for
an inclusive start. When a question is answered, the answer goes into these pages, the
specification or a decision record.
