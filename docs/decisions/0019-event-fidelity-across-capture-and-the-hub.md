# 0019. Event fidelity across Capture and the hub

> - ***One event, two views.** The *common view* is on every event and is the same from the
>   archive and from live. An optional *native view*, off by default, holds what AMQP
>   delivered; an archive event has none.*
> - ***Envelope:** sequence number, enqueued time, partition key and the fixed-type fields of
>   the properties section are the same from both. Message and correlation ids are strings,
>   in Capture's form. The offset is optional in the output, off by default. Every event
>   carries an origin flag: archive or live.*
> - ***Properties:** `string`, `long`, `double`, `bytes` and `null` as sent; narrower integers,
>   booleans, floats, characters, UUIDs and timestamps in Capture's form from both.*
> - ***Mangled values that can be recognised are never delivered.** In the common view they are
>   absent, and reported by a "dropped" indicator, a capped warning and a count. That includes
>   any string that ends with a space and then Capture's error text. The native view carries
>   what the hub delivered.*
> - ***Three types are unsupported,** by decision: `decimal32`, `decimal64` and a character
>   outside the basic plane. One value of each type was probed in each of two places, as an
>   application property and as the message body, and each stopped Capture for its
>   partition. No stall ended by itself while watched. The live reader drops such a property as point 5
>   sets out, with the indicator, and delivers such a body as the bytes received; no archive event has held one.*
> - ***A stalled archive is noticed, not waited on.** When the hub stays ahead of the archive
>   for a set time, the reader reads live, and delivers a gap item when continuity cannot be
>   established. Turning Capture off and on ended a stall caused by a property, but Capture
>   did not write what it had missed, so the archive kept a hole.*
> - ***One known exception to "the same":** an unsigned value above the signed maximum is a
>   negative `long` from the archive and absent from live.*
> - ***The promise covers the storage mappings measured** on 17 and 18 December 2026, and those
>   the acceptance gate adds, subject to the limits in point 12. The record is not accepted until each case of the gate has a
>   verified rule, is unsupported, is a named exception, or is covered by a stated limit.*
> - ***Left out:** the epoch gap (issue #15), and eager or lazy decoding.*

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
two sets of probe events: 38 sent by the Python and .NET SDKs, and 91 sent by the Python SDK,
each alone on its own partition of three temporary hubs. Of the 91, Capture stored 88, and 3
stopped it. The comparison with live comes from 56 events of one partition, read both live
and from Capture. These are measurements, not rules of the service.

| What | Measured |
| --- | --- |
| Hub-assigned fields | Offsets and millisecond enqueued times were the same live and in Capture, in the 56 events compared. So were data bodies. AMQP value and sequence bodies were not compared automatically |
| Properties section and message annotations | Stored in one map, the properties-section fields under hyphenated names. The two times are stored as strings. An annotation named `subject` was stored as that field; when the properties section set a subject too, the decoded record held the properties section's value |
| Message and correlation ids | Stored as strings, whatever type was sent: an unsigned number as its decimal digits, above the signed maximum too; a UUID in lowercase with hyphens; the bytes `01 02 03` as `010203`; empty bytes as an empty string |
| Stored unchanged | `string`, `long`, `double` and binary values, as application properties and as annotations. That includes an empty string, empty bytes, a NaN, both infinities and both zeros. A null application property was stored as null |
| A null annotation | Not stored: the record has no entry for its key |
| Values that keep their value and lose their type | Integers of 8, 16 and 32 bits, unsigned 64-bit values up to the signed maximum, booleans, floats, a character of the basic plane, a UUID, timestamps, and a symbol (one client). Measured as application properties and as annotations |
| Values replaced | A `decimal128`, a list, a map and an array, as application properties and as annotations, and three described types as application properties. Each became a string ending in `cannot be converted to an Avro type`. The map and the array came from one client |
| Values wrapped | Each unsigned 64-bit value sent above the signed maximum became a negative `long`: 2^63 + 5, 2^63 and 2^64 − 1 as application properties, and 2^63 and 2^64 − 1 as annotations |
| A value clamped | One timestamp value beyond year 9999 (1 January 10000) was sent in two events, as a property and as an annotation. Each stored the string `9999-12-31T23:59:59.9999999`, with no `Z`. Both events were stored: Capture did not leave a whole event out |
| Values that stopped Capture | One `decimal32`, one `decimal64` and the character U+1F600, each sent as an application property. See below |
| Not stored | The header, the footer, delivery annotations and the hub's `x-opt-sequence-number-epoch` annotation |

**Three values stopped Capture.** A `decimal32` and a `decimal64`, both 12.5, and the
character U+1F600, which is outside the basic plane (code points up to U+FFFF), were each
sent once as an application property, alone on a partition for which Capture wrote a file
every 60 seconds, empty windows included.

- The hub accepted each event. Capture then wrote nothing more for that partition, not even
  an empty file, in the 7 minutes or so observed. The partitions of the other 88 probes went
  on writing, and so did the control partitions and an idle one.
- On another hub, a partition received a burst of probes that held all three values, at
  19:07 UTC. No blob has been created for that partition since 19:02:42 UTC: none at checks
  up to 22:07 UTC that day, nor at a check on 21 December at 10:15 UTC, about 63 hours on.
  Later ordinary events did not restart Capture: the hub's last sequence number on the
  partition rose to 273 by 19:42 UTC. Nothing has been tried to restart it; the run below
  used fresh hubs instead.
- On 18 December that was the whole measurement: one value of each type, as an application
  property, on one namespace. Calling the three types unsupported is a design decision that
  goes wider.
- The bytes sent are valid AMQP 1.0. The probe wrote them itself, because the Python SDK has
  no encoder for these types.
- The same three values sent as message annotations failed to send. The reason was not
  recorded.
- The character U+00E9 was stored as a string, as a property and as an annotation.

**What ended a stall.** A second run, on 20 December 2026, used three fresh hubs on the same
namespace, A, B and C. Capture wrote a file every 60 seconds, empty windows included. B's
retention was set to one hour. Capture can be turned off and on only for a whole hub.

- **The stall again.** A `decimal32` application property, sent once to partition 1 of A and
  of B, stopped Capture for that partition. On C, a `decimal32`, a `decimal64` and the
  character U+1F600, each sent once as the message body (an AMQP value section), alone on a
  partition, each stopped Capture for its partition. A string and a `long` sent as the value
  body were stored. The hub accepted each of these sends.
- **None ended while watched.** Capture wrote no file for a stalled partition until Capture
  was turned off, on A and B, or until the run ended, on C.
- **Turning Capture off and on ended it,** on A and on B, where a `decimal32` property had
  stopped it. It was not tried on C's body stalls. Capture resumed at the first event after
  the on, on every partition, the stalled one included.
- **There was no backfill.** By the end of the run, Capture had not written the events it
  missed:
  - On the stalled partition, the archive lacks every event from the start of the window that
    held the stalled event up to the on: 45 events on A. Those include an ordinary event
    sent about 15 seconds before the stalled event, in the same window.
  - On the hub's other partitions with traffic, it lacks the events sent between the off and
    the on.
  - On A, the hub still held the stalled partition's missing events when Capture came back
    on.
  - In the files, the hole shows only as windows with no file and a jump in sequence
    numbers.
- **Retention was late.** On B, set to one hour, the stalled event was still in the hub more
  than two hours after it was sent. It left between two reads of the partition's properties
  at 04:06:57 and 04:07:57 UTC, around the time Capture was turned off. So removal came later
  than the setting, and whether a stall ends when the hub drops the stalled event was not
  observed.
- **The events that held one of the three types:** the Python SDK reader did not receive them
  (its decoder lacks these types).

The SDK's maintainers closed the report of the replaced and wrapped values,
[azure-sdk-for-net#65782](https://github.com/Azure/azure-sdk-for-net/issues/65782): Capture's
serialization is the Event Hubs service's, and they pointed to Azure support and Microsoft
Q&A. The replaced and wrapped values, and the stall, are reported to Microsoft. Meanwhile
Spruit works around the behaviour.

The maintainer set the direction: keep the envelope fields exact; never deliver mangled data,
from either source; keep the design simple. A consumer may take the lowest common denominator
or opt in to AMQP's own data, and a consumer that opts in must take a deliberate step for
events read from Capture. He then decided the three points that were open: two views, the
native view off by default, and a native view that carries, exactly as the hub
delivered them, the values Capture does not store correctly. After the stall was found he
decided two more: the three types are unsupported, and the reader gets a rule for noticing a
stalled archive. Of the rules the probes prompted, he decided two: a timestamp after year
9999 is dropped from both origins, and an annotation named like a properties-section field
follows what Capture does.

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
     times as strings; their names fix their type, so they are read back as timestamps. A
     creation or expiry time after year 9999 leaves the field unset from both origins, with
     the indicator of point 7. That is proposed until probed: what Capture stores for such a
     time in these two fields is not measured.

   `message-id` and `correlation-id` can be a string, an unsigned number, a UUID or bytes.
   Capture stored each as a string, and the stored form does not show which type was sent:
   empty bytes and an empty string were both stored as an empty string. So in the common
   view both ids are strings, in Capture's form, and the live reader converts them:

   | Sent | Delivered |
   | --- | --- |
   | A string | As sent |
   | An unsigned 64-bit number | Its decimal digits. A value above the signed maximum does not wrap |
   | A UUID | Lowercase with hyphens |
   | Bytes | Two hexadecimal digits for each byte. The bytes probed were `01 02 03`, so the case of the letters is not yet measured |

   Both reserved texts of point 5 apply to an id, and to every string field of the
   properties section, as to any other string of the common view. They apply on both
   origins, after conversion, and after point 6 has settled which value fills a field. An id
   or a field that holds a reserved text is left unset, with the indicator.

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
     `null`. An empty string, empty bytes, a NaN, the infinities and a negative zero are
     delivered as sent too. The exceptions are the reserved texts below.
   - **Converted to Capture's form** by the live reader. Each row is what Capture stored,
     measured as an application property and as a message annotation.

     | Sent | Delivered |
     | --- | --- |
     | Integers narrower than 64 bits | `long`, the same value |
     | Unsigned 64-bit up to the signed maximum | `long`, the same value |
     | Boolean | `long` 1 or 0 |
     | Float | `double`, the same value: 0.1 sent as a float reads 0.10000000149011612 |
     | Character of the basic plane; symbol (one client) | `string` |
     | UUID | `string`, lowercase with hyphens |
     | Timestamp | `string`, as `2026-12-18T03:48:48.6900000Z`; the milliseconds are kept |

   - **Dropped:** from live, a `decimal128`, a described type, a list, a map, an array and
     an unsigned value above the signed maximum. From both origins, a string that ends with a
     space and then `cannot be converted to an Avro type`. That ending is reserved: a
     sender's own string with it is dropped too.
   - **Unsupported: `decimal32`, `decimal64` and a character outside the basic plane.** The
     live reader drops them, with the indicator, as application properties, and as message
     annotations that point 6 passes to point 5. The archive reader has no rule for them,
     because no archive event has held one. This rule is a decision, and wider than
     the measurement: one value of each type was probed in each of two places, as an
     application property and as the message body, and a `decimal32` property was sent again
     on two fresh hubs. Each stopped Capture for its partition until Capture was turned off
     and on, or the observation ended (point 15).
   - **A message body of one of the three types** (an AMQP value section) is delivered as its
     bytes as received: the encoded section, its descriptor and type mark included. It is not a
     dropped value, and does not set the indicator. Capture stored a string and a `long` sent as the value body as
     encoded sections too. The reader does not decode the value; a consumer that does may find that its
     AMQP library refuses it or changes it. Data that a sender put in an ordinary data body can hold
     the very same bytes, and nothing in a Capture record tells the two apart. What a consumer is
     told about that is open, in [#16](https://github.com/pcshrosbree/spruit/issues/16).
   - **A timestamp after year 9999** is dropped from both origins. The live reader drops
     it, with the indicator. One such value was probed, in two events: as a property and as
     an annotation. Capture stored both events, each with the text
     `9999-12-31T23:59:59.9999999`, which no timestamp within range produces. That text is
     reserved, like the ending: a string exactly equal to it is dropped from both origins.
     The comparison is with the text as stored, which has no `Z`; the reader never
     normalises a string before comparing it.
   - **Order.** The live reader converts first, then applies the reserved texts to the
     resulting string, as the archive reader applies them to the stored one. A symbol with
     the reserved ending is therefore dropped from both.
   - **On the wire.** For live events, the AMQP type and value as encoded on the wire decide
     which rules of points 2, 5, 6 and 8 apply, and the conversions start from them. An AMQP
     library can map a value to another type, or change it, as it decodes; that must not
     change which rule applies or what the conversion gives. The archive's rules are
     unchanged, and the order of conversion and checks above still holds.
   - **Provisional, until the acceptance gate is met:** a type not yet probed in a place is
     dropped from live there. The archive may hold it in some form, so the two origins can
     differ for it. Today that covers a described type as an annotation. The three
     unsupported types as annotations are not provisional: the live reader drops one when point 6 passes it to
     this point. What Capture would store for one is not known.
6. **Message annotations** are handled in this order:
   - the hub's own fields and, in the archive, the properties-section fields are taken out
     for the envelope. Each properties-section field taken out passes the type check below
     before it is accepted;
   - annotations that only live carries are left out of the common view, by name;
     `x-opt-sequence-number-epoch` is the one known. Spike D saw four hub annotations on every message
     it received; the other three are the envelope's sequence number, offset and enqueued time;
   - a null annotation is left out, without the indicator. Capture stored nothing for it, so
     the archive cannot show that it was sent;
   - an annotation named like a properties-section field follows what Capture stored for
     `subject`, in four steps:
     - If the properties section sets the field, the field wins. The annotation is left
       out, unchecked and without the indicator: the decoded archive record gives one
       value for the name, and cannot establish that an annotation was sent as well.
       Whether Capture's encoded map keeps both is open (see the gate). The live reader
       can see the clash, so it warns and counts it.
     - Otherwise the annotation is the candidate for the field. The live reader converts
       it to Capture's form first, so that both origins judge the same representation.
     - The type check is on the stored form, and covers both origins. The archive cannot
       tell an annotation that filled a field from the field itself, so the archive
       reader checks every properties-section field it takes out, and the live reader
       checks the value it has selected for the field. A value that does not fit the
       field's type is dropped, with the indicator, before either origin accepts it.
     - The reserved texts apply last, as point 2 says.

     The first two steps are measured for `subject` with string values. For the other names,
     and for the third step, the gate probes one name of each kind of field. Its result stands
     for the other names of that kind;
   - the sender's other annotations follow point 5.
7. **Dropped values are reported, never delivered.** Point 8 is the one value that cannot be
   recognised, and so is delivered from the archive.
   - Decoding an event's properties gives the properties and a "dropped" indicator together.
     The indicator does not change once given. If decoding is deferred, it exists when the
     properties are first read; a consumer that never reads them never sees it.
   - The reader warns for the first values it drops, up to a cap. The warning gives the
     partition, the event's sequence number, the kind of value and the place it was in. It
     never prints the key or the value
     ([decision 0030](0030-telemetry-interfaces-and-names.md), point 7). For one of the three
     unsupported types, the warning says that such a value stopped Capture for its partition
     where it was measured.
   - Telemetry counts conversions and drops by kind, for the properties the reader has
     decoded. Live counts by AMQP type. The archive sees only what Capture stored, so its
     drops have three kinds of their own. Each drop is counted once, by the check that dropped it; for a field of the
     properties section, point 6's type check comes before the reserved texts:

     | Kind | What the archive reader dropped |
     | --- | --- |
     | `capture-error-text` | After any type check of a field, a string with the reserved ending of point 5. Which type it replaced cannot be told, nor whether a sender wrote it |
     | `timestamp-out-of-range` | After any type check of a field, a string equal to the reserved text of point 5 for a timestamp after year 9999 |
     | `field-type-mismatch` | Any value that fails point 6's type check of the properties-section field it was stored under, a string with either reserved text included |

8. **One mangled value cannot be caught.** Capture stored each unsigned value probed above
   the signed maximum as a negative `long`: 2^63 + 5, 2^63 and 2^64 − 1 as application
   properties, and 2^63 and 2^64 − 1 as annotations. Nothing in the file shows it. The rule
   covers every such value among the application properties, and among the annotations
   that remain after point 6's selection and type check: from the archive the `long` is
   delivered; from live the value is dropped, with the indicator, the warning and the count. This is the one
   known case where the common view depends on the origin. An id is not affected: point 2.
9. **The native view** holds the AMQP sections as the hub delivered them: the header, the
   delivery annotations, the message annotations, the properties section with its ids in
   their original types, the application properties in their original types, and the footer.
   - **It preserves whatever the hub delivers,** the values the common view drops included:
     a decimal, a described type, a list, a map, a large unsigned value, a string with a
     reserved text. The common view never has them. The rule against mangled data forbids
     damaged representations, not what the hub itself delivered.
   - **It promises to keep what arrives, not what was sent.** [Spike D](../../spikes/results/spike-d.md#raw-section-mode)
     read the raw bytes of 115 messages on 21 December 2026. The three unsupported types
     arrived as application properties. A later look at the same bytes, not on that page, also
     found an array as an application property and a null annotation. The same three types as
     annotations were refused when they were sent. One `decimal128` annotation, sent as 12.5, arrived as
     1.25 × 10⁻⁴⁶⁰⁷; the logs do not show where it changed.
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
    mappings measured on the dates above, and for those the acceptance gate adds. For message
    bodies that means data bodies, and any other body whose encoded bytes have been compared
    with live.
    - Capture can change what it stores without changing the schema, and a blob does not say
      which behaviour wrote it.
    - Two checks sample for such a change: the comparison of point 14, and an opt-in live
      test that sends one event per kind and compares both the raw stored values and the
      delivered events with the recorded ones. They are samples, not proofs. An overlap event
      may lack the affected kind, and a reader that never leaves the archive compares
      nothing. The live test never sends the three unsupported types: each stopped Capture
      for a partition when it was probed.
    - On a confirmed change, the reader warns and counts, and a record that supersedes this
      one revises the rules for the affected kinds. Blobs give no boundary between the old
      behaviour and the new, so for those kinds the promise does not hold around the change.
13. **Invariant 8 becomes:** "An event has a common view, and an event read live may also have
    a native view. For the storage mappings that decision 0019's promise covers, the common view
    is the same whether the event was read from a blob or over AMQP, apart from its origin flag and
    the one exception that decision names, an unsigned 64-bit property above the signed
    maximum. The reader never uses the native view to decide order, de-duplication,
    continuity or checkpoints."

    This record leaves invariants 11 and 12 untouched. The merge orders events by the key of
    [MERGE-1](../../spec/merge.md#merge-time). Of what that key uses, the enqueued time and the sequence number are
    envelope fields, which do not depend on the origin; a missing or differing enqueued time is
    [#16](https://github.com/pcshrosbree/spruit/issues/16)'s (MERGE-5). How a source gets its id is open in MERGE-8.
14. **The seam check.** Continuity is decided first and unchanged, on sequence number, offset
    and enqueued time ([invariants 4, 5 and 7](../design/invariants.md)). Where identity
    cannot be established, after a forced promotion included, the reader emits a gap item as
    now. Only when continuity holds does the reader compare the overlap event's common view
    from the two origins. The comparison leaves out the origin flag and expects the exception
    of point 8. To recognise that case from either side, the copy kept for the comparison
    holds the key and kind of each property dropped, not only the indicator, and for an
    unsigned value above the signed maximum the `long` Capture would store for it (the same
    64 bits read as signed). The indicators are compared after point 8's keys are set aside. Any other
    difference is a warning and a telemetry count, never a gap item. The warning names the
    envelope fields or the kinds of property that differ, never a key or a value.
    After a resume there is no earlier copy to compare; the reader skips this comparison,
    never the continuity check.
15. **A stalled archive.** Capture can stop writing a partition while the hub still receives
    its events; the three types of point 5 did this, as application properties and as
    message bodies (one value of each type in each of two places), and no stall ended by
    itself while watched. Turning Capture off and on ended a stall that a `decimal32`
    property had caused, with no backfill: the archive kept a hole on the stalled partition
    and on the hub's other partitions with traffic (see Context). It was not tried on a stall
    that a message body had caused. The reader does not wait on the archive without limit.
    - **Noticing.** While it waits for the next blob, the reader asks the hub for the
      partition's newest sequence number, as
      [the reader design](../design/reader.md#switching-policy) already allows. The archive
      is *stalled* when, for a configured time, the hub has held a later event than the
      archive and no blob has brought one. An archive that holds no event at all counts:
      any event in the hub is later.
    - **The reader then reads live,** whatever lag the consumer accepts. Its *reference* is
      the last delivered event or, after a resume, the checkpoint's sequence number, offset
      and enqueued time
      ([decision 0017](0017-checkpoints-per-partition-committed-per-group.md)). With a
      reference, it opens the receiver at the reference, inclusive, and makes the overlap
      check of [invariant 4](../design/invariants.md). It emits a warning and a telemetry
      count. If the stream has yielded its first event, it also emits a mode-change item
      once the check has an outcome; before the first event, choosing where to begin is not
      a switch. If the overlap holds, nothing was lost, and there is no gap item.
    - **When the overlap cannot be made,** [invariant 7](../design/invariants.md) applies.
      The reader emits a gap item with the bounds it knows, after the mode change if there
      is one. The mode change says that the archive had stalled; the gap item's reason names
      the check that failed, as after any other switch to live:
      - *The hub no longer holds the reference,* because the reader was slow or the
        checkpoint is older than the hub's retention. The reason is the specification's
        `live-position-missing`. The bounds are the reference and the first event the hub
        returned.
      - *The hub holds no later event at all,* because every one has expired. The reference
        is gone here too. The lower bound is the reference and the upper bound is unknown.
        The reader emits the item then; it does not wait for an event to bound it. Reading
        resumes with the next event the hub delivers. Which reason this gap carries, and how
        the reader tells this case from a check still pending, are open
        ([#40](https://github.com/pcshrosbree/spruit/issues/40)).
    - **A new reader that starts at the earliest event,** with an archive that holds no
      event, has no reference and nothing to check. It starts at the hub's earliest event
      and emits no gap item: a start at the earliest event makes no continuity claim,
      whatever the archive holds. Other starts follow the specification's rules for starts.
    - **Back to the archive.** While the archive holds no event, or its newest event is
      earlier than the last delivered one, the archive only trails. The reader stays live
      as long as the hub holds its position, and that is no failed check of
      [invariant 5](../design/invariants.md) and no gap item. Once the archive reaches or
      passes the last delivered event, the reader returns only with invariant 5's
      confirmation: a blob holds that event. If the archive has passed it without holding
      it, the reverse seam has failed. Whenever neither source can establish continuity,
      invariant 7 applies.
    - **Checkpoints are unchanged.** A position does not record its origin, and nothing
      about the stall is stored. A reader resumed past the archive's end starts live as
      above, and notices the stall again.
    - **What the reader cannot know.** From the blobs alone it cannot know the Capture
      interval, or whether empty windows are written. So it cannot tell a stall from a delay
      or from a quiet partition; that is why the rule asks the hub and takes its time from
      configuration. Nor can it know whether a stall will end. Where Capture was turned off
      and on, it then wrote only later events, so an archive can resume past a hole. While
      the last delivered event is in the hole, invariant 5's confirmation keeps the reader
      from returning: no blob holds that event. It does not cover a hole that begins after
      that event; continuity across such a hole is open (see the gate). Nor can the reader
      tell from the hub's retention setting how long the hub holds an event: on a hub set to
      one hour, an event stayed more than two hours.
    - **Invariants 4 to 7 keep their wording.** The detection design is future work, in
      [#40](https://github.com/pcshrosbree/spruit/issues/40). Its scope is the default
      time, how often the hub is asked, how the hub's answers tell the cases above apart, a
      reader that cannot reach the hub, and what Capture writes after a stall.

### Before acceptance

The maintainer decides whether to accept this record after one more run, when every case has an
outcome. The cases are each type and each edge value, in each place it can occur: an application property, a message
annotation, a field of the properties section, and the message body. Each ends in one of four outcomes:

- a common rule, verified from both origins;
- unsupported. For a property or an annotation that means dropped from both origins, which needs the archive to be able
  to recognise it, or never to hold it, as with the three types of point 5. A message body of those types has
  the rule of point 5, verified live alone;
- a named exception, like point 8's, written into invariant 8, and followed by the replay promise and the tests below;
- a limit that this record states, and that the maintainer agrees to by accepting it.

**What the probes of 18 December settle.** They settle what Capture stores, for these cases:

- Together with the earlier probes, every primitive AMQP type, and a list, a map and an
  array, sent as an application property, now either has a stored form or stopped Capture.
  As a message annotation the same holds, apart from the three sends that failed.
- An unsigned 64-bit value up to the signed maximum, which point 5 had as "not yet probed".
- The edge values: 0.1, a NaN, both zeros and both infinities, as a float and as a double;
  unsigned 64-bit zero, the signed maximum, one above it and the largest value; a boolean
  false; a character and a string outside ASCII; an empty string and empty bytes; and a
  timestamp before 1970.
- Message and correlation ids as an unsigned number, a UUID and bytes. Their type cannot be
  told from the stored form.
- A null annotation, and an annotation that shares the name `subject` with the
  properties-section field: the decoded record held the properties section's value.
- A string and a symbol with the reserved ending were stored with their text unchanged, as
  a property, as an annotation and, for the string, as an id.
- Whether Capture leaves a whole event out of a blob and carries on. In the 91 probes it
  never did. Both events with a timestamp beyond year 9999 were stored, with the value
  clamped. Three events stopped Capture instead: for as long as they were observed, their
  partitions' archives ended before them.

**What spike D settles.** On 21 December 2026 it read the raw bytes of 115 messages live, with two
libraries ([results](../../spikes/results/spike-d.md#raw-section-mode)). The rules above were then applied to those bytes, and
the results compared with what Capture had stored on 18 December for the same kind of value in the same place. The script that did this is not in the repository.

- For 96 messages, both sides gave the same result for the same value. For 10, it is not certain that Capture had been given
  the same value; the rule gave the right kind of result. For 4, the results differ as point 8 says. Three held one of the
  three types as a property, which the live rule dropped. Two were control messages.
- This compared single values, sent on different days, not whole events: Capture was off during spike D. Each message was sent
  once.
- A later look at the same bytes showed that a second encoder's symbol and map each had the same type on the wire as the first encoder's.

Separately, one record of 18 December, in which an annotation and a field were both named `subject`, was read again entry by
entry. Its encoded map held the name once, with the properties section's value.

**What one more run has to show.** With Capture on, each event is read live and looked for in Capture, so that both
sides see the same event:

- the kinds that spike D could compare in kind only, every field of the properties section, and a timestamp
  whose milliseconds are not zero;
- a symbol and a map from a second client;
- a described type, as an application property and as an annotation;
- **a timestamp before year 1.** If Capture clamps it to a text that a timestamp within
  range also produces, the archive cannot recognise it. It then becomes a second named
  exception in invariant 8, like point 8's;
- a creation time and an expiry time after year 9999, for the proposed rule of point 2;
- an annotation named like each kind of properties-section field, for the proposed rules of point 6: with a value that
  fits the field's type, with one that does not, and with a value that competes with the real field. The stored map is read
  entry by entry, so that a name held twice would show;
- the letter case of a bytes id; a timestamp further past year 9999 than the one probed; and a NaN with a
  payload;
- an ordinary string as an AMQP value body. Spike A compared the content of four value and sequence bodies by hand; this compares
  the section's bytes.

With Capture off, and read live alone: each of the three types as an AMQP value body, for the rule of point 5. No value
known to stop Capture is sent to a hub where Capture is on.

A value that stops Capture in that run is recorded, and not tried again. It then needs one of the four outcomes like any other.

**Limits that this record states.** No run is planned for these:

- **The three types as a message body, from the archive.** Each stopped Capture, so no archive event has held one.
- **Other AMQP value bodies, and sequence bodies.** Their encoded bytes have not been compared between the two origins. The common view's
  promise leaves them out until that comparison is made.
- **The three types as message annotations.** On 18 December their sends failed, for a reason not recorded. On 21
  December they were refused, with `amqp:invalid-field` for the two decimals and `amqp:decode-error` for the
  character; the log does not show whether the hub refused them.
- **Annotation names.** One name of each kind of field is probed, and stands for the others of its kind.
- **Other values of the three types.** One value of each was tried. Spruit treats every other as one that may stop Capture.
- **Whether a stall ends** by itself (one had not in about 63 hours), when the hub drops the stalled event, or when Capture is turned off and on after a stall that a message
  body caused. On B the stalled event left the hub around the time Capture was turned off, so that case was not seen.
  These are questions of [#40](https://github.com/pcshrosbree/spruit/issues/40).
- **Continuity across a hole in the archive.** Where a `decimal32` property had stalled it, turning Capture off and on
  restarted Capture, and it did not fill in what it had missed: on the stalled
  partition, and on the hub's other partitions with traffic (see Context).
  [Invariant 6](../design/invariants.md) can flag a missing window, where empty files are
  written, or warn of a jump in sequence numbers; neither shows which events were lost, or that any were. This record
  promises no continuity for a partition whose archive may have such a hole.

AMQP does not allow a list, a map or an array as an application property value, so those
probes are tolerance cases: they show what happens when a client sends one anyway. The hub
accepted each. A described type keeps its drop rule as provisional until it is probed in each
place it is allowed.

When the gate is met, the provisional rule of point 5 goes.

## Consequences

- **Replay.** A replay from blobs gives the same common view as live, apart from the origin
  flag and the exception of point 8, for the mappings verified so far and for data bodies.
  The native view cannot be replayed from blobs.
- **A stalled archive ends a replay while it lasts. Turning Capture off and on left a
  hole.** Where it was measured, a partition's archive ended before the event that stopped
  Capture, and no stall ended by itself while watched: none on the restart run's hubs, and
  the first one had written nothing for about 63 hours at the last check (see Context). A
  replay from blobs ends there. Where a `decimal32` property had stalled it, turning
  Capture off and on restarted Capture, but it did not write what it had missed: on
  the stalled partition from the window of the stalled event, and on the hub's other
  partitions with traffic from the off to the on. Once the hub no longer holds those events,
  they cannot be read from either source.
- **A reader that only waited for blobs may open a receiver.** A consumer that accepts a lag
  of a Capture window otherwise needs none. During a stall it takes one, which counts
  against the hub's limits on readers.
- **Until a stall is noticed, the partition delivers nothing.** In a group its watermark
  stops, and the group's stall policy decides what the merged stream does for that time.
- **Two views have a price.** There is a second API. A system that already reads AMQP must
  move those reads to the native view and say what it does when there is none. The reader may
  hold a property twice while the native view is on.
- **With the native view off,** a consumer that expects AMQP's data finds none until it sets
  the option.
- **The guide tells senders what survives Capture:** a string (unless it is a reserved
  text), a signed 64-bit integer, a double, bytes and null as sent; the converted
  kinds in Capture's form; anything else only in the body, except the three types below. It
  warns that a `decimal32`, a `decimal64` or a character outside the basic plane, sent as an
  application property or as the message body (an AMQP value section), stopped Capture for
  the whole partition where it was measured, and that, after a `decimal32` property had
  stopped it, turning Capture off and on restarted it but left a hole in the archive. It says
  that the names of
  the properties-section fields are reserved: a sender does not use one as an annotation's
  name. A reader cannot warn at
  compile time, since it never sees the sender's code. An analyzer for senders' code is
  possible later work.
- **The decoder's expected schema.** The 132 files whose writer schema was checked on 17
  December all differ from the documented schema: the application properties' union has a
  `null` member. So do the 843 files downloaded on 18 December, 91 of them holding records;
  their system properties' union has no such member. Against the documented schema, all of
  them would take the generic fallback of
  [decision 0012](0012-hand-written-avro-decoder.md). The specification keeps the
  documented schema and the observed one apart, and both decoders apply the rules of this
  record.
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
  documented result for each origin. The three unsupported types have no blob. Their cases
  are fixtures: recorded AMQP messages built from the bytes that were sent. They are not
  part of the opt-in live test. The hub delivered them as application properties to spike D; as message
  bodies that is not yet verified. The
  stall rule is tested with an archive that stops growing.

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
chosen because the native view exists to preserve whatever the hub delivers. A system that
depends on those values would lose them from the one view that can carry them.

### A marker value in place of a dropped property

It shows "set but lost" inside the properties, but adds a sixth kind that every consumer must
handle. The "dropped" indicator shows the loss without it.

### Waiting for a stalled archive, or reporting a gap at once

A reader that goes on waiting for the next blob needs no new rule. It was not chosen because
the wait is silent and has no end, and the events age out of the hub meanwhile. A gap item as
soon as the stall is noticed was not chosen either: while the hub still holds the events,
nothing is lost, and the overlap check proves it.

## Open

- Whether `x-opt-enqueued-time` is in every record, old files included: a question to add
  to [#16](https://github.com/pcshrosbree/spruit/issues/16), which covers the enqueued time's
  sources and formats. The deterministic order of
  [invariant 11](../design/invariants.md) and the seam check's comparison of times depend on
  it: a fallback to Capture's whole-second string would make the order depend on a file's
  age.
- AMQP value and sequence bodies. Capture stores them as encoded sections. Until that is
  verified against live, the common view's promise covers data bodies only. How a consumer can tell an
  encoded section from plain data that holds the same bytes is a question for
  [#16](https://github.com/pcshrosbree/spruit/issues/16).
- How two `double` values compare, for the comparison of point 14. Capture kept the sign of
  a zero, so zeros can be compared by their bits. One NaN of each width was probed; whether
  Capture keeps a NaN's payload is not measured.
- Whether a stall ever ends by itself (one has not in about 63 hours), or when the hub drops
  the stalled event.
  Turning Capture off and on ended a stall caused by a property on two hubs, and Capture then
  wrote only later events (see Context). Both questions go to
  [#40](https://github.com/pcshrosbree/spruit/issues/40).
- How the native view gets the sections as they arrived. Spike D got the received bytes of all 115 messages from both .NET
  libraries: from Microsoft.Azure.Amqp through its public `ToStream()`, and from AMQP Lite through members that are not public
  ([results](../../spikes/results/spike-d.md#raw-section-mode)). For Rust it is not known.
