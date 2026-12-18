# 0019. Event fidelity across Capture and the hub

> **TL;DR:**
>
> - **One event, two views.** The *common view* is on every event and is the same from the
>   archive and from live. An optional *native view*, off by default, holds what AMQP
>   delivered; an archive event has none.
> - **Envelope:** sequence number, enqueued time, partition key and the fixed-type fields of
>   the properties section are the same from both. The offset is optional in the output, off
>   by default. Every event carries an origin flag: archive or live.
> - **Properties:** `string`, `long`, `double`, `bytes` and `null` as sent; narrower integers,
>   booleans, floats, characters, UUIDs and timestamps in Capture's form from both.
> - **Mangled values that can be recognised are never delivered.** In the common view they are
>   absent, and reported by a "dropped" indicator, a capped warning and a count. That includes
>   any string that ends with Capture's error text. The native view carries the hub's intact
>   originals.
> - **One known exception to "the same":** an unsigned value above the signed maximum is a
>   negative `long` from the archive and absent from live.
> - **The promise covers what was measured** on 17 and 18 December 2026, and what the
>   acceptance gate adds. The record is not accepted until every AMQP type has a verified rule.
> - **Left out:** the epoch gap (issue #15), and eager or lazy decoding.

- **Status:** Proposed
- **Date:** 2026-12-18
- **Deciders:** Peter Shrosbree
- **Issue:** [#33](https://github.com/pcshrosbree/spruit/issues/33)

## Context

[Invariant 8](../design/invariants.md) requires the same event to be identical whether it is
read from a Capture blob or over AMQP, and [the reader design](../design/reader.md#fidelity)
leaves open how. Capture does not store what was sent.

[Spike A](../../spikes/results/spike-a.md#what-capture-stores) measured the following on 17
and 18 December 2026, on one Standard namespace. What Capture stored for each kind comes from
38 probe events sent by the Python and .NET SDKs; the comparison with live comes from 56
events of one partition, read both live and from Capture. These are measurements, not rules
of the service.

| What | Measured |
| --- | --- |
| Hub-assigned fields | Offsets and millisecond enqueued times were the same live and in Capture, in the 56 events compared. So were data bodies. AMQP value and sequence bodies were not compared automatically |
| Properties section and message annotations | Stored in one map, the properties-section fields under hyphenated names. The two times are stored as strings. The ids probed were strings |
| Application properties stored unchanged | `string`, `long`, `double`, binary and null values |
| Application properties that keep their value and lose their type | Integers of 8, 16 and 32 bits, booleans, a float, a character, a UUID, timestamps, and a symbol (one client) |
| Application properties replaced | A `decimal128`, three described types, a list and a map (one client) each became a string ending in `cannot be converted to an Avro type` |
| Application property wrapped | The one unsigned 64-bit value sent above the signed maximum became a negative `long` |
| Not stored | The header, the footer, delivery annotations and the hub's `x-opt-sequence-number-epoch` annotation |

The SDK's maintainers closed the report of the replaced and wrapped values,
[azure-sdk-for-net#65782](https://github.com/Azure/azure-sdk-for-net/issues/65782): Capture's
serialization is the Event Hubs service's, and they pointed to Azure support and Microsoft
Q&A. So Spruit works around the behaviour.

The maintainer set the direction: keep the envelope fields exact; never deliver mangled data,
from either source; keep the design simple. A consumer may take the lowest common denominator
or opt in to AMQP's own data, and a consumer that opts in must take a deliberate step for
events read from Capture. He then decided the three points that were open: two views, the
native view off by default, and a native view that carries, exactly as the hub
delivered them, the values Capture does not store correctly.

## Decision

Two words are used below. An event's *origin* is where it was read from: the *archive* (a
Capture blob) or *live* (the hub, over AMQP). It is not the partition source of
[invariant 1](../design/invariants.md), which is the same whichever origin serves an event.

1. **One event, two views.** The common view is on every event. The native view is optional
   and exists only on events read live. A setting says whether the reader keeps the native
   view; it never changes what the common view returns.
2. **The envelope is the same from both origins.** It holds:
   - the sequence number;
   - the enqueued time in milliseconds, from `x-opt-enqueued-time`;
   - the partition key;
   - the fixed-type fields of the properties section. Capture stores the creation and expiry
     times as strings; their names fix their type, so they are read back as timestamps.

   `message-id` and `correlation-id` can be a string, an unsigned number, a UUID or bytes.
   Only string ids were probed, so how Capture stores a `ulong`, a UUID or a bytes id is not
   yet known, nor whether its type can be told from the stored form. The
   proposed rule, until the id probes of the acceptance gate: in the common view they follow
   the property rules of point 5.

   Fields that only Event Hubs has, such as the properties section's, are part of the Event
   Hubs connector's common view, not of the core envelope, which
   [decision 0013](0013-mixed-broker-groups-through-connectors.md) limits to the fields every
   broker has.
3. **The offset is optional in the common view, and off by default.** The reader always keeps
   its own record of the last delivered event of each partition (sequence number, offset and
   enqueued time), whatever the options, because the seam check and the checkpoint
   ([decision 0017](0017-checkpoints-per-partition-committed-per-group.md)) need it. The aim
   is that an offset nobody asked for costs nothing per event. That is a goal to measure, not
   a promise.
4. **Every event carries an origin flag.** It is per event and survives the merge: a merged
   batch can hold events of both origins. The core names the values *archive* and *live*;
   "Capture" and "AMQP" are names on the Event Hubs connector's surface.
5. **Common properties.**
   - **As sent:** a `string`, a `long` (a signed 64-bit integer), a `double`, `bytes` or
     `null`. The one exception is the reserved ending below.
   - **Converted to Capture's form** by the live reader. Each row was measured as an
     application property, except where it says "not yet probed"; such a row is proposed
     until the acceptance gate. As message annotations, only strings, signed 32-bit integers,
     booleans, timestamps and bytes were measured.

     | Sent | Delivered |
     | --- | --- |
     | Integers narrower than 64 bits | `long`, the same value |
     | Unsigned 64-bit up to the signed maximum (not yet probed) | `long`, the same value |
     | Boolean | `long` 1 or 0 |
     | Float | `double` |
     | Character; symbol (one client) | `string` |
     | UUID | `string`, lowercase with hyphens |
     | Timestamp | `string`, as `2026-12-18T03:48:48.6900000Z`; the milliseconds are kept |

   - **Dropped:** from live, a decimal, a described type, a list, a map and an unsigned value
     above the signed maximum. From both origins, a string that ends with a space and
     then `cannot be converted to an Avro type`. That ending is reserved: a sender's own string with it is
     dropped too.
   - **Order.** The live reader converts first, then applies the reserved ending to the
     resulting string, as the archive reader applies it to the stored one. A symbol with that
     ending is therefore dropped from both.
   - **Provisional, until the acceptance gate is met:** a type not yet probed is dropped from
     live. The archive may hold it in some form, so the two origins can differ for it. A row
     of the table applied in a section where it was not measured is provisional too.
6. **Message annotations** are handled in this order:
   - the hub's own fields and, in the archive, the properties-section fields are taken out
     for the envelope;
   - annotations that only live carries are left out of the common view, by name;
     `x-opt-sequence-number-epoch` is the one known;
   - the sender's own annotations follow point 5.
7. **Dropped values are reported, never delivered.** Point 8 is the one value that cannot be
   recognised, and so is delivered from the archive.
   - Decoding an event's properties gives the properties and a "dropped" indicator together.
     The indicator does not change once given. If decoding is deferred, it exists when the
     properties are first read; a consumer that never reads them never sees it.
   - The reader warns for the first keys it drops, up to a cap.
   - Telemetry counts conversions and drops by kind, for the properties the reader has
     decoded. Live counts by AMQP type. The archive cannot tell which type an error text
     replaced, so it counts those as one kind.
8. **One mangled value cannot be caught.** Capture stored the unsigned value above the signed
   maximum as a negative `long`, and nothing in the file shows it. From the archive the
   `long` is delivered; from live the property is dropped, with the indicator, the warning
   and the count. This is the one known case where the common view depends on the origin.
9. **The native view** holds the AMQP sections as the hub delivered them: the header, the
   delivery annotations, the message annotations, the properties section with its ids in
   their original types, the application properties in their original types, and the footer.
   - **It carries the values Capture does not store correctly** (a decimal, a described type, a list, a
     map) exactly as the hub delivered them. The common view never has them. The rule against
     mangled data forbids damaged representations, not intact originals; over AMQP these
     values are intact. By the same rule the native view carries a large unsigned value and a
     string with the reserved ending.
   - **An archive event has no native view.** Its absence is explicit in how the connector
     exposes the native view: an option in F#, a nullable reference in C#, and in Rust an
     optional value when the native view of an event is asked for. Rust's output stays
     columnar ([decision 0009](0009-rust-output-is-columnar.md)); this adds no row field.
   - **It belongs to the Event Hubs connector's surface,** not to the core event, because it
     is specific to AMQP.
10. **The native view is off by default, and is built second.** The common view is built
    first; the native view is added when a consumer needs it.
11. **Little or no work for data the consumer ignores.** The native view is not kept unless
    asked for. Each rule above looks at one value alone, so nothing forces the reader to
    decode a property before the consumer reads it, except the seam comparison of point 14,
    which decodes the overlap event's properties. This is a goal, to be measured. Eager or
    lazy decoding is a separate question.
12. **What the promise covers.** The common view is the same from both origins for the storage
    mappings measured on the dates above, and for those the acceptance gate adds.
    - Capture can change what it stores without changing the schema, and a blob does not say
      which behaviour wrote it.
    - Two checks sample for such a change: the comparison of point 14, and an opt-in live
      test that sends one event per kind and compares both the raw stored values and the
      delivered events with the recorded ones. They are samples, not proofs. An overlap event
      may lack the affected kind, and a reader that never leaves the archive compares
      nothing.
    - On a confirmed change, the reader warns and counts, and a record that supersedes this
      one revises the rules for the affected kinds. Blobs give no boundary between the old
      behaviour and the new, so for those kinds the promise does not hold around the change.
13. **Invariant 8 becomes:** "An event has a common view, and an event read live may also have
    a native view. For the storage mappings recorded in decision 0019, the common view is the
    same whether the event was read from a blob or over AMQP, apart from its origin flag and
    the one exception that decision names, an unsigned 64-bit property above the signed
    maximum. The reader never uses the native view to decide order, de-duplication,
    continuity or checkpoints."

    Invariants 11 and 12 are untouched. The merge key is the enqueued time, the partition
    source's id and the sequence number. The id comes from configuration; the other two are
    envelope fields that do not depend on the origin.
14. **The seam check.** Continuity is decided first and unchanged, on sequence number, offset
    and enqueued time ([invariants 4, 5 and 7](../design/invariants.md)). Where identity
    cannot be established, after a forced promotion included, the reader emits a gap item as
    now. Only when continuity holds does the reader compare the overlap event's common view
    from the two origins. The comparison leaves out the origin flag and expects the exception
    of point 8. To recognise that case from either side, the copy kept for the comparison
    holds the key and kind of each property dropped, not only the indicator, and for an
    unsigned value above the signed maximum the `long` Capture would store for it (the same
    64 bits read as signed). The indicators are compared after point 8's keys are set aside. Any other
    difference is a warning and a telemetry count, never a gap item.
    After a resume there is no earlier copy to compare; the reader skips this comparison,
    never the continuity check.

### Before acceptance

The record is accepted only when the probe matrix is closed. The matrix is defined by section
and by the types AMQP permits there: for each type and each edge value, in each place it can
occur (application property, message annotation, properties-section id), a probe ends in one
of three outcomes:

- a common rule, verified from both origins;
- unsupported: dropped from both origins, which needs the archive to be able to recognise it;
- a named exception, like point 8's, written into invariant 8.

One probe checks whether Capture drops a whole event when it cannot convert a value, such as
a timestamp beyond year 9999. If it does, the archive has a hole that nothing between two
blobs can detect ([invariant 6](../design/invariants.md)), and that is resolved before
continuity is promised for such events.

AMQP does not allow a list, a map or an array as an application property value, so the list
and map probes there are tolerance cases: they show what happens when a client sends one
anyway. Described and compound values keep their drop rule as provisional until probed in
each place they are allowed.

When the gate is met, the provisional rule of point 5 goes.

## Consequences

- **Replay.** A replay from blobs gives the same common view as live, apart from the origin
  flag and the exception of point 8, for the mappings verified so far and for data bodies.
  The native view cannot be replayed from blobs.
- **Two views have a price.** There is a second API. A system that already reads AMQP must
  move those reads to the native view and say what it does when there is none. The reader may
  hold a property twice while the native view is on.
- **With the native view off,** a consumer that expects AMQP's data finds none until it sets
  the option.
- **The guide tells senders what survives Capture:** a string (unless it ends with the
  reserved text), a signed 64-bit integer, a double, bytes and null as sent; the converted
  kinds in Capture's form; anything else only in the body. A reader cannot warn at compile
  time, since it never sees the sender's code. An analyzer for senders' code is possible
  later work.
- **The decoder's expected schema.** The 132 files whose writer schema was checked all differ
  from the documented schema: the application properties' union has a `null` member. Against
  the documented schema, all of them would take the generic fallback of
  [decision 0012](0012-hand-written-avro-decoder.md). The specification keeps the documented
  schema and the observed one apart, and both decoders apply the rules of this record.
- **Memory at the seam.** The comparison of point 14 needs the common view of the last
  delivered event of each partition, as a bounded copy or a digest, held under the group's
  memory budget.
- **The epoch gap** goes to [issue #15](https://github.com/pcshrosbree/spruit/issues/15).
  Capture did not store `x-opt-sequence-number-epoch` in the records compared, on a namespace
  without geo-replication. Whether that matters after a forced promotion is a question for
  #15. The maintainer's suggestion for that investigation: after a promotion, read further back from the hub,
  not from Capture.
- **If the service is fixed,** a later record adds kinds.
- **Tests.** Golden data holds one case per kind, from both origins. The differential and
  switch-position tests expect the same common view, and for the exception of point 8 the
  documented result for each origin.

## Alternatives considered

### One accessor that changes with the origin

With a setting on, `Properties` would return AMQP's types on live events and Capture's forms
on archive events. It is the simplest migration: a system that already reads AMQP keeps its
code, and there is one API and one copy of each property. It was not chosen because a
property's type then depends on the origin. A cast fails loudly, but a type test such as
`is bool` silently takes the other branch. A property column cannot keep one type. And five
closed kinds may let .NET hold a value without boxing, which a value of any AMQP type would
not (not yet checked).

### The native view on by default

AMQP's data would be there with no configuration, so no consumer is surprised by its absence
on the first day. It was not chosen because a consumer could then come to depend on that data
without a deliberate step, and first meet its absence at its first archive event, in a
backfill. Every consumer would also keep the sections, at a cost not yet measured, and the
native view would have to ship in the first release.

### A native view without the values the common view drops

The rule against mangled data would then need no interpretation, and one rule would cover both views. It was not
chosen because those values are intact over AMQP. A system that depends on them would lose
what the hub delivered whole, which is what the native view is for.

### A marker value in place of a dropped property

It shows "set but lost" inside the properties, but adds a sixth kind that every consumer must
handle. The "dropped" indicator shows the loss without it.

## Open

- Whether `x-opt-enqueued-time` is in every record, old files included: a question to add
  to [#16](https://github.com/pcshrosbree/spruit/issues/16), which covers the enqueued time's
  sources and formats. The deterministic order of
  [invariant 11](../design/invariants.md) and the seam check's comparison of times depend on
  it: a fallback to Capture's whole-second string would make the order depend on a file's
  age.
- AMQP value and sequence bodies. Capture stores them as encoded sections. Until that is
  verified against live, the common view's promise covers data bodies only.
- How two `double` values compare when they are NaN or zeros of different sign, for the
  comparison of point 14.
- A null annotation, a sender's annotation that shares a name with a properties-section
  field, and a field stored twice. None has a measured rule; all three are in the gate.
- Whether each AMQP library exposes the encoded sections, so that the native view can be
  those bytes, and the wire types the hub delivers. Both need a receiver that reads the raw
  sections, proposed in [#33](https://github.com/pcshrosbree/spruit/issues/33) as an
  addition to [spike D](https://github.com/pcshrosbree/spruit/issues/13).
