# The per-partition hybrid reader

> **TL;DR:** The reader reads one partition from Capture blobs until they run out, then switches to the live hub, checking at each switch that no event was lost or repeated. It returns to the blobs when it falls far behind, and reports any break it cannot prove away as a gap.

> **Status:** design; not implemented yet. The exact rules go into [`spec/`](../../spec/README.md)
> once the spikes against real Capture files and a real hub have been run.

The reader presents one partition ([invariant 1](invariants.md)) as one continuous stream. It
reads old events from Capture blobs and recent ones from the hub over AMQP. The point where it
moves between the two is the *seam*, and at each seam the reader checks continuity.

## States

1. **Seeking.** Resolve the requested start (earliest, latest, sequence number, time) to a
   blob and record, or to a live position.
2. **Archive.** Read blobs in name order, decode, emit.
3. **Seam check.** When no newer blob exists, open AMQP at the last delivered sequence number,
   inclusive, and verify the overlap ([invariant 4](invariants.md)).
4. **Live.** Receive over AMQP.
5. **Back to Archive.** When lag behind the hub's tail exceeds a threshold, or the hub reports
   the position is no longer retained, return to step 2 using the reverse seam check
   ([invariant 5](invariants.md)).

If a check fails in either direction, the reader emits a *gap item*, the stream item that
reports the break to the consumer ([invariant 7](invariants.md)). It then continues from the
best known position.

## Attaching

- Read the capture configuration (destination account, container, name format, window
  settings) from Azure Resource Manager, or accept it as explicit configuration. The name
  format is customisable, so never hard-code the default path.
- Report how far back history goes: the first event of the first blob, and the hub's own
  earliest retained sequence number.

## Seeking

- **By time.** Blob names are times, so this is a prefix listing. Start one blob earlier than
  the target, because a blob named T holds events enqueued before T. Then skip events enqueued
  before the target time.
- **By sequence number.** Blob names do not carry sequence ranges. Binary-search the blob list.
  For each blob the search examines, read only its first Avro block, with a ranged GET.
- **Index.** Cache one entry per blob: name, first sequence number, first enqueued time, size
  and ETag. Avro has no footer, so a blob's last sequence number is bounded by the next blob's
  first. The index may be persisted as a sidecar.

## Archive mode

- After the last listed blob, list again before deciding the archive is exhausted. New blobs
  appear every window.
- An empty window produces a file with a header and no records. Skip it, but count it as
  evidence of cadence: Capture ran for that window ([invariant 6](invariants.md)).
- A blob in the archive access tier cannot be read without rehydration. Report it as a gap or
  an error according to configuration.

## Switching policy

- Go live only when the archive is exhausted.
- Return to the archive only when lag exceeds a few Capture windows, or when the hub no longer
  retains the position (see [States](#states)). The lag threshold gives hysteresis: without it
  the reader would flap between sources.
- Emit a mode-change item on every switch, telling the consumer that the reader has switched
  source ([invariant 9](invariants.md)).

## Fidelity

The two sources must produce identical events ([invariant 8](invariants.md)).

- Blob records give body bytes and two maps whose values are long, double, string or bytes
  (see the [Avro record schema](platform-facts.md#avro-record-schema)). AMQP gives richer
  types and several body section kinds.
- The event type is the lowest common denominator: sequence number, offset, enqueued time,
  partition key, system properties, application properties, body bytes.
- `EnqueuedTimeUtc` is a string in Avro and must be parsed. Its exact format is to be
  confirmed from real files.
- The acceptance test is differential: read the same range both ways and compare every field.
  See [Testing strategy](testing-strategy.md).

## Situations the reader must handle

- Capture enabled after the hub already held events.
- Capture disabled and later re-enabled.
- Blobs deleted or tiered by a storage lifecycle policy.
- Hub retention shorter than the capture delay, so the oldest hub event is newer than the
  newest blob's last event.
- Partitions added to a Premium or Dedicated hub while running.
- Compacted hubs, where sequence numbers are sparse by design.
- A forced geo-replication promotion. The seam check compares offset and enqueued time as well
  as sequence number, so a number that now names a different event is caught.

The platform behaviour behind each of these is in [Platform facts](platform-facts.md). Several
details are open questions for the spikes to settle, such as what the hub returns when the
reader asks for an inclusive start at a sequence number the hub no longer retains.
