# Core model and invariants

> **TL;DR:** Fourteen numbered rules that the rest of the design follows: how a partition is read, how continuity is proven between archive and live, how gaps, watermarks and the merge behave, and what delivery guarantee the consumer gets. Changing one needs the maintainer's agreement and a decision record.

> **Status:** design; not implemented yet.

Everything else in the design follows from these rules. They are design decisions, not
implementation details: changing one, or working around one, needs the maintainer's agreement
and a [decision record](../decisions/README.md).

The numbers are stable. Cite an invariant by its number, for example "invariant 4".

1. **Partition source.** The unit of reading is one partition: namespace, hub and partition
   id, with its own credentials and its own capture location and name format.
2. **Position.** A position is the sequence number of the last event delivered from that
   partition. It does not record whether the event came from a Capture blob or from the hub
   over AMQP, so the same checkpoint works with either.
3. **Sequence numbers increase but have holes.** Never test for `last + 1`. Use sequence
   numbers for ordering and de-duplication only.
4. **Continuity is proven by overlap.** When moving from blob to AMQP, open the receiver at the
   last delivered sequence number, inclusive. If the first event back is that same event
   (sequence number, offset and enqueued time all match), the stream is continuous. Drop the
   duplicate and carry on. If the first event back has a later sequence number, the position
   has aged out of the hub.
5. **The same rule in reverse.** When falling back from AMQP to blob, find the blob that
   contains the last delivered event and confirm the event is there. Then continue from the
   next record.
6. **Blob to blob relies on Capture.** There is nothing to overlap between consecutive blobs.
   With empty files enabled, the blob cadence can be checked. A jump in sequence number above a
   configurable threshold raises a warning.
7. **Gaps are never silent.** If a break in continuity cannot be proven away, the consumer
   receives a gap item. The item carries the known bounds of the break and the reason.
8. **One event type.** Events read from a blob and from AMQP must be identical after
   normalisation. See [Fidelity](reader.md#fidelity).
9. **Stream items are a union.** A stream yields event batches, watermarks (see invariant 10),
   mode changes and gap items. A mode change tells the consumer that the reader has switched
   between blobs and AMQP. It is informational; a consumer may ignore it.
10. **Watermarks.** A watermark at time W is a promise that the partition will deliver no
    further event enqueued before W.
11. **Deterministic merge.** A merged stream orders events by enqueued time, then source id
    (the partition source of invariant 1), then sequence number. Watermarks only decide when an
    event may be released, never the order. Replaying from blobs therefore yields the same
    order as reading live.
12. **Cross-hub order is approximate.** Enqueued times come from different brokers' clocks.
    The merge is deterministic, giving the same order on every replay, but across hubs that
    order may not match the real order of events.
13. **Backpressure end to end.** Every buffer is bounded. A slow consumer stalls the reader; it
    never causes unbounded memory growth or dropped events.
14. **Delivery guarantee.** At-least-once from the last checkpoint. Within one run, each event
    is delivered once and in order.

## Where each invariant is applied

| Invariant | Applied in |
| --- | --- |
| 1 | [Architecture](architecture.md), [The per-partition reader](reader.md#attaching) |
| 2, 14 | [Coordination and checkpoints](coordination.md#checkpoints) |
| 3 | [The per-partition reader](reader.md), [Platform facts](platform-facts.md#observed-behaviour-not-in-the-documentation) |
| 4, 5, 6, 7 | [The per-partition reader](reader.md#states) |
| 8 | [The per-partition reader](reader.md#fidelity) |
| 9 | [.NET and F#](dotnet.md), [Rust](rust.md) |
| 10, 11, 12 | [Partition groups and merge](groups-and-merge.md#merge) |
| 13 | [Partition groups and merge](groups-and-merge.md#merge), [Performance](performance.md), [.NET and F#](dotnet.md#rx-and-trill) |
