# The event model

> *An event is to have the same fields and the same values whether it was read from a Capture blob or live over AMQP, with the exceptions and the limits that this page names. This page says what the
> fields are, where each comes from in either source, how a value is converted so that both agree, and what happens to a value that
> cannot be kept. It also adds the event's fields to the canonical form that golden data uses. It covers events
> however they were sent: over AMQP, through Kafka's endpoint or over HTTPS.*

> **Status:** specified in part, with open points ([#16](https://github.com/pcshrosbree/spruit/issues/16)). Its golden data for events
> from a Capture file is in [`testdata/stream/`](../testdata/stream/README.md); [`testdata/live/`](../testdata/live/README.md) has made-up live messages with the events that they give, some with wrong values in them. [`testdata/message-limits/`](../testdata/message-limits/README.md) has messages with very many properties (EVENT-22). The tests of both libraries read them all. [`testdata/pairs/`](../testdata/pairs/README.md) has 59 recorded events, each as a live message and in one of Capture's files. Cases for all conversions are still to come
> ([#19](https://github.com/pcshrosbree/spruit/issues/19)). Both libraries make events by these rules, from a Capture file and from the bytes of a live message. The second part is internal, and no program can call it yet. In .NET, an internal reader can also receive messages from a hub. It has been tested with a stand-in for one, and in [one run on Azure](../spikes/results/first-read-run.md). Rust has such a receiver too, and it has received events from a real hub in [one run on Azure](../spikes/results/rust-second-read-run.md).
>
> **Evidence:** the rules for events sent over AMQP rest on the runs of [decision 0019](../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md). For the other two there is [one run](../spikes/results/kafka-run.md), in December 2026 on one Standard namespace: ten events sent through
> Kafka's endpoint and one over HTTPS, each read live and from Capture.

The items that carry events are in [Stream items](stream-items.md), and the order of events across partitions is in
[the merge rules](merge.md). How a Capture file is decoded is in [The Capture file](capture-file.md); this page begins where a decoder
hands over a record.

## How firm each rule is

| Mark | Meaning |
| --- | --- |
| **[settled]** | Rests on an invariant or an accepted decision, most often [decision 0019](../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md) |
| **[decided]** | Decided for this page, in [decision 0045](../docs/decisions/0045-the-event-model.md) or in the one that the rule names |
| **[open]** | Not decided. The text gives the question |

## Terms

- **Record:** one event as Capture stores it, an Avro record with the fields `SequenceNumber`, `Offset`, `EnqueuedTimeUtc`,
  `SystemProperties`, `Properties` and `Body` ([Platform facts](../docs/design/platform-facts.md#avro-record-schema)).
- **Message:** one event as the hub delivers it over AMQP, made of sections: header, delivery annotations, message annotations,
  properties, application properties, body and footer.
- **Origin:** *files* for a record, *live* for a message.
- **Common view:** what every event has, the same from both origins, except for the offset (EVENT-16) and one value (EVENT-13).
- **Native view:** an option, on live events only, that keeps the AMQP sections as the hub delivered them.
- **Dropped:** a value that the common view leaves out because it cannot be the same from both origins. The event says that something was
  dropped (EVENT-14).

## Fields

- **EVENT-1 [settled]. Two views.** Every event has the common view. The native view is off by default, and a setting turns it on for live events. The setting never
  changes the common view, and the reader never uses the native view to decide order, duplicates, continuity or checkpoints.
- **EVENT-2 [settled]. The fields of the common view:**

  | Field | Type | From a record | From a message | Present |
  | --- | --- | --- | --- | --- |
  | Sequence number | signed 64-bit integer | `SequenceNumber` | annotation `x-opt-sequence-number` | Always |
  | Enqueued time | UTC time in whole milliseconds | `x-opt-enqueued-time` in `SystemProperties` | annotation `x-opt-enqueued-time` | Always (EVENT-4) |
  | Offset | string | `Offset` | annotation `x-opt-offset` | When asked for (EVENT-5) |
  | Partition key | string | `x-opt-partition-key` in `SystemProperties` | annotation `x-opt-partition-key` | When the event has one. EVENT-17 has another rule for events sent through Kafka's endpoint |
  | Application properties | map from string to value (EVENT-8) | `Properties` | the application properties section | Always; may be empty |
  | Annotations | map from string (EVENT-12) to value, apart from the application properties | the rest of `SystemProperties` (EVENT-12) | the rest of the message annotations | Always; may be empty |
  | Body | bytes, or none (EVENT-6) | `Body` | the body sections | See EVENT-6 |
  | Fields of the properties section | by name (EVENT-10) | in `SystemProperties`, under hyphenated names | the properties section | When set |

  **[decided]** The sender's annotations have a map of their own, so that an annotation cannot be taken for an application property with the same name.

  These are the fields of an Event Hubs event. EVENT-18 says which of them the core knows.
- **EVENT-3 [settled]. Two things travel with an event and are not part of it:** its origin, and its merge time
  ([decision 0026](../docs/decisions/0026-merge-time-is-a-running-maximum.md)). The origin can differ between two readings of one event. The merge time is the same if both readings began with the same checkpoint and admitted the same events
  ([MERGE-3](merge.md#merge-time)). Otherwise it can differ.
- **EVENT-4. Enqueued time.**
  - **[settled]** It comes from `x-opt-enqueued-time` in both origins, which counts milliseconds from 1970-01-01T00:00:00Z.
  - **[decided]** The reader never uses a record's `EnqueuedTimeUtc`, which had whole seconds only in the files seen. A decoder still checks that it is UTF-8 and hands it on (CAP-24, CAP-28). So it does not matter whether the format of that string can vary.
  - **[settled]** An event without a time in milliseconds stops the read with an error ([decision 0037](../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md), point 3).
    **[decided]** That means an `x-opt-enqueued-time` that is missing, is not a `long` in a record or a `timestamp` in a message, or lies outside the years 1 to 9999. While the reader looks for a start, [ITEM-19](stream-items.md#starts-and-resumes) says when this and EVENT-5 count. The error names the event's sequence number. The good events that are due before it are delivered first, from a Capture file also those of its own block ([decision 0069](../docs/decisions/0069-the-good-events-before-a-bad-one-are-delivered.md)). The merge time comes from this time and the seam checks compare it, so without
    it the event can be neither ordered nor checked. In a group the error ends the merged stream too
    ([decision 0032](../docs/decisions/0032-how-a-merged-stream-ends.md)), also in one that carries on past a quiet partition ([decision 0033](../docs/decisions/0033-a-group-that-carries-on.md)), and a restart that reads the same event fails again.
  - **Which records lack the field.** Every record looked at in Spruit's own runs has it, however the event was sent. In [one published sample of 2019](https://markobigdata.com/2019/08/08/capturing-messages-in-event-hubs-to-blob-storage/),
    sent through Kafka's endpoint, the records shown do not. So Kafka alone is not the reason; whether the file's age is, is not known. If such records turn out to be common, the rule above is looked at again.
  - **[settled]** If the two origins give different times for one event, and its sequence number and offset can be used in both, the seam check fails and the stream yields a gap item
    ([ITEM-18](stream-items.md#gap-items), [decision 0029](../docs/decisions/0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)).
- **EVENT-5 [settled]. Offset.** It is off by default in the output. The reader always keeps the last delivered event's offset for its own checks. **[decided]** It is
  compared as the string it is, leading zeros included, and never as a number, also when the output leaves it out. Event Hubs gives the offset as a string, and nothing says that it is always a number: Microsoft's Java client marks `getOffset()`, which gives a `Long`, as obsolete, and that method returns `null` if the offset [could not be represented as a `long`](https://learn.microsoft.com/java/api/com.azure.messaging.eventhubs.eventdata). The seam checks only ask whether two offsets are the same, and comparing the strings answers that without assuming a form.
  An offset that is not empty and has a form not seen before, such as one that is not decimal
  digits, is reported, and does not stop the read.
  - **[decided]** An event without a usable offset stops the read with an error, as one without a time does (EVENT-4). That means an empty `Offset` in a record, and in a message an `x-opt-offset` that is missing, empty or not a string. The checks need it. The good events that are due before it are delivered first (decision 0069).
  - **[decided]** The same holds for a message whose `x-opt-sequence-number` is missing or not a `long`. The reader looks at this field first, then at the enqueued time, then at the offset, and the first fault gives the error. For a message that cannot be read, EVENT-20 says which of the three count. Its error names the partition, and the last event that this read delivered, if there is one.
  - **A gap item before such an error.** If the fields that can be used show a gap, its gap item comes first. Its upper side is `null` if the event's number or time cannot be used ([ITEM-22](stream-items.md#what-is-not-an-item)). A mismatch needs all three fields of both events (ITEM-18).
- **EVENT-17 [decided]. The partition key is a string.** The first of these that applies gives it, from both origins:
  1. **The event has an annotation `x-opt-kafka-key` whose value is bytes.** The hub sets it on an event that was sent through Kafka's endpoint with a key. The rule looks only at the annotation, since nothing else shows how an event was sent. The partition key is then those bytes read as UTF-8, and an empty key gives an empty string. If they are not valid
     UTF-8, the event has no partition key. That sets no indicator, because nothing is lost: the key itself is among the annotations, byte for byte (EVENT-12). Whenever this step applies, `x-opt-partition-key` is left out unchecked, however often it is there.
  2. **The event has an annotation `x-opt-partition-key` whose value is not null.** A live value is first converted by the table of EVENT-9. If the result is a string, it is the partition key. If not, it is dropped, as the field `partition-key`.
  3. **Otherwise the event has no partition key.** That alone sets no indicator.

  A partition key is given as it is: the texts of EVENT-9 are not looked for in it.
  - **Why Kafka needs a rule of its own.** For an event sent through Kafka's endpoint with a key, the hub delivers the key twice live: its bytes as `x-opt-kafka-key`, and as text in `x-opt-partition-key`. Capture stored only the first, for all seven such events
    measured. So the text cannot come from `x-opt-partition-key` in both origins. In the six events whose key was valid UTF-8, step 1 gives what the hub gave live. For the seventh, the bytes `ff fe 00 80`, the hub put U+FFFD in place of each byte that was not valid, so
    different keys can become the same text. Spruit does not deliver that text.
  - **Not measured:** a sender that sets `x-opt-kafka-key` itself, and a partition key that is not an AMQP string.
  - **What a consumer has to know.** A key that is not text, such as a number in eight bytes, can be valid UTF-8 by chance: the number 1 is, and 128 is not. So a consumer of events with such keys reads `x-opt-kafka-key`, and not the partition key.

## The core's event

- **EVENT-18 [decided]. The core's event has three fields: a position, a time and a body.** The core serves every broker, so its event holds only what every broker has, and the rest is carried separately
  ([decision 0013](../docs/decisions/0013-mixed-broker-groups-through-connectors.md)). For each field:

  | Field of an Event Hubs event | In the core? | Why |
  | --- | --- | --- |
  | Sequence number | Yes, as the event's *position* | Every broker gives an event an ordered place in its partition, which can be a number, a string or a compound id. The core puts the positions of one partition in order and does not interpret them ([decision 0029](../docs/decisions/0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)), so it does not call this one a sequence number |
  | Enqueued time | Yes, as the event's *time* | The merge time comes from it. Kafka has a time too, which the sender may have set, so the core does not promise that the broker set it |
  | Body | Yes: bytes, or none | Every broker carries bytes. Kafka, too, keeps no value apart from an empty one, and gives the first a meaning of its own |
  | Application properties | No | Kafka's headers are the nearest thing, and they differ in kind: a header's value is bytes or null, and a name can occur twice. A common form would lose the types of the one or the repeats of the other |
  | Partition key | No | It is Event Hubs' own, and a string (EVENT-17). A Kafka key is bytes, and is part of the data |
  | Offset | No | It is a string of Event Hubs' own, for the connector's checks |
  | Annotations, the fields of the properties section | No | They are AMQP's |
  | The "dropped" indicator | No | It speaks of properties, annotations and fields, which the core does not have |

  - **What travels with the event** (EVENT-3) is the core's as well: its origin, its merge time and, in a merged stream, the id of its source ([MERGE-14](merge.md#items-of-the-merged-stream)) and its release time
    ([decision 0033](../docs/decisions/0033-a-group-that-carries-on.md)).
  - **A checkpoint has two parts,** for an event that it names. The core knows the position, the time and, if the event was delivered, the merge time. Whatever else a connector needs for its own checks is the connector's data: the core stores it with the position and hands it back unread. For Event
    Hubs that is the offset. These are the values that a checkpoint keeps of an event, and this page adds none. A stored checkpoint also says what kind of read it came from
    ([decision 0039](../docs/decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)) and which connector its position belongs to ([decision 0013](../docs/decisions/0013-mixed-broker-groups-through-connectors.md)).
  - **Why so few.** If the types are made so that they can grow, a field can be added to the core later without breaking a consumer. Taking one out breaks every consumer that uses it.
  - **What this does not say:** how a connector's event and the core's event are related in each language. That is an internal matter until the connector interface is designed, when a second connector exists
    ([decision 0007](../docs/decisions/0007-connector-interface-stays-internal.md)). The second connector then tests this list.
- **EVENT-19 [decided]. The whole event reaches the consumer.** The core relies on the three fields, and passes on the event that the connector made, with every field it has.
  - **The stream's type names the event's type,** in both languages, as in `StreamItem<TEvent>`. So a program that reads a hub has every field of an Event Hubs event without a cast ([the API sketch](../docs/design/api.md#read-one-partition)).
  - **It holds for** the stream of a partition, the merged stream of a group, and the F# and Rx adapters. The Trill adapter makes the engine's payload from an event, and has the whole event to make it from; what goes in is the consumer's choice. None of them leaves a field out because the core does not know it.
    So a consumer of a merged group of Event Hubs partitions gets application properties, partition key and all, as from one partition.
  - **Arrow is different,** because its output is columns with names and types, and not events. From the three fields alone it can give a position, a time and a body. The other columns that [the Rust page](../docs/design/rust.md#arrow-output) suggests, the offset and
    the partition key, and any column made from properties, need the Event Hubs event. So the Arrow adapter has to know that event, or be told by the connector or the consumer which columns to make. Which of these is **[open]**, with the mapping of properties to Arrow.
  - **In a group with several brokers** each event is whole too, but its other fields depend on the broker. What such a group's event type is, and how a consumer reaches those fields, is **[open]**, with the connector interface.
  - A held event counts in the read-ahead budget with all its fields ([invariant 13](../docs/design/invariants.md)).

## Body

- **EVENT-6. The body is bytes, or there is none.**

  | Body of the message | In the record | The common view gives | Firmness |
  | --- | --- | --- | --- |
  | One data section | its bytes | the same bytes | [settled] |
  | One empty data section | `bytes` of length zero | an empty body | [settled] |
  | No body section | `null` | no body, which differs from an empty one | [decided]; three events measured, from both origins |
  | Several data sections | all their bytes, joined in order | the same | [decided]; one event with two sections measured, from both origins |
  | A string as an AMQP value | the encoded section, descriptor included | the same encoded bytes | [settled] |
  | Another AMQP value, or AMQP sequences | the encoded sections, where Capture stored them | the encoded bytes, as received or as stored | [open]: one sequence and one `long` had [the same bytes in both](../testdata/pairs/README.md). No others have been compared, so nothing is promised |
  | An AMQP value that holds a `decimal32`, a `decimal64` or a character outside the basic plane | none: each value tried stopped Capture | the encoded bytes, as received live | [settled]. For the character, decision 0019 states a limit |

- **EVENT-7 [decided]. The common view does not say which kind of body it was.** The files cannot tell: a data section that starts with the bytes
  `00 53 77` looks the same in a record as an encoded AMQP value. Nor can they tell one data section from several. So the documentation has to say that a body can be an encoded section. An optional helper, on the Event Hubs connector's surface, tries to
  read bytes as one; that they decode does not prove that they were one. The native view says what a live message held.

## Property values

- **EVENT-8 [settled]. A value has one of five kinds:** `string`, `long` (signed, 64 bits), `double`, `bytes` or `null`. They are the ones that a record can hold.
- **EVENT-9 [settled]. Converting a live value.** The type and value on the wire decide, not the type that an AMQP library maps it to:

  | On the wire | The common view gives |
  | --- | --- |
  | `string`, `long`, `double`, `binary`, `null` | As sent, bit for bit: a NaN with its payload, an infinity and the sign of a zero are kept |
  | A narrower integer, signed or unsigned; `ulong` up to 2^63 − 1 | `long`, the same number |
  | `boolean` | `long` 1 or 0 |
  | `float` | `double`, widened exactly. A NaN's payload moves to the top bits of the wider one: `7fc12345` becomes `7ff82468a0000000` |
  | `char` up to U+FFFF, but for the next row | `string` of that character |
  | `char` from D800 to DFFF, which is half a character | Dropped (EVENT-21) |
  | `symbol` | `string` |
  | `uuid` | `string`, lower case with hyphens |
  | `timestamp` in the years 1 to 9999 | `string` such as `2026-12-18T03:48:48.6900000Z`: seven digits after the second, then `Z` |
  | `timestamp` after the year 9999 | Dropped |
  | `timestamp` before the year 1 | In an application property: dropped. In an annotation: the `string` `0001-01-01T00:00:00.0000000Z`. In a creation or expiry time: the same, given as a time (EVENT-10) |
  | `ulong` from 2^63 on | Dropped. See EVENT-13 |
  | `decimal32`, `decimal64`, `char` above U+FFFF | Dropped. Each value tried as an application property or a body stopped Capture. None got into an annotation: the sends failed |
  | `decimal128`, a list, a map, an array, a described type | Dropped. The reader does not look inside, so a list or a map whose own count is wrong is dropped in the same way |
  | A `string` that is not UTF-8, a `symbol` that is not ASCII, a `boolean` that is neither true nor false | Dropped (EVENT-21) |

  **Three texts are special,** in a record and in a live string after its conversion. The comparison is exact, and a sender's own string with such a text is treated in the same way:

  | Text | In an application property | In an annotation, or a field of the properties section that a record holds as a string, the two times included |
  | --- | --- | --- |
  | Ends in a space and `cannot be converted to an Avro type` | Dropped | Dropped |
  | `9999-12-31T23:59:59.9999999` | Dropped | Dropped |
  | `0001-01-01T00:00:00.0000000` | Dropped | Replaced by the same text with a `Z` at its end, and not dropped |

  - **[decided]** A `float` NaN is widened by its bits, and never by an arithmetic conversion: the sign is kept, the exponent is all ones, and the 23 bits of the fraction become the top 23 of the 52. A processor's own conversion can
    set a bit in a signalling NaN, so two implementations could differ. **[open]** What Capture stores for a signalling NaN: none was measured.
- **EVENT-10 [settled]. The fields of the properties section** are message id, user id, to, subject, reply-to, correlation id, content type, content encoding, absolute expiry
  time, creation time, group id, group sequence and reply-to group id. The two times are given as times, although a record holds them as strings. The user id is bytes, the group sequence is a number from 0 to
  2^32 − 1, and the others are strings.

  How a field gets its value, in this order, from both origins:
  1. **Choose.** The properties section's own value wins. An annotation with the same name is then left out, unchecked and without the indicator. If the section does not set the field, such an annotation fills it.
  2. **Convert,** for live. An annotation follows EVENT-9, whatever its name. Of the section's own values, the message id and the correlation id follow EVENT-11, and the others follow EVENT-9. So a creation or expiry time becomes a string with seven digits after the second, `0001-01-01T00:00:00.0000000Z` if it is before the year 1; after the year 9999 it is dropped.
  3. **Replace** `0001-01-01T00:00:00.0000000` by the same text with a `Z`, as EVENT-9 says.
  4. **Check the type,** on the value that steps 1 to 3 gave. A value that does not fit is dropped: the field is unset, with the indicator.

     | Field | Fits |
     | --- | --- |
     | User id | `bytes` |
     | Group sequence | a `long` from 0 to 2^32 − 1 |
     | Creation time, absolute expiry time | a `string` that is a real date of the Gregorian calendar, applied to all years, and a UTC time, written exactly like `2026-12-20T10:00:00.1230000Z`: four digits for the year, seven after the second of which the last four are zeros, then `Z`. The year is 0001 to 9999, the hour 00 to 23, the minute and the second 00 to 59, and every digit is one of `0` to `9` |
     | Every other field | a `string` |

  5. **Drop** the other two texts of EVENT-9. The field is then unset, with the indicator. The text that Capture stores for a creation or expiry time after the year 9999 already fails step 4, since it has no `Z`.

  A creation or expiry time that passes is then given as a time. What Capture stores for one before the year 1 was not measured; the rule assumes the text that it stored for an annotation ([decision 0019](../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md)).
- **EVENT-11 [settled]. The message id and the correlation id are strings,** whatever type was sent: a number becomes its decimal digits, also from 2^63 on, a `uuid` its lower-case text, and bytes
  become two hexadecimal digits each, with capital letters. A value of any other type follows EVENT-9, and is dropped if that gives no string (EVENT-10, step 4), as with a `boolean` or a `double`.

## Annotations

- **EVENT-12 [settled]. From the message annotations, or a record's `SystemProperties`, in this order:**
  1. **[decided]** An annotation whose value is null is passed over at once, without the indicator, because Capture stores nothing for it. For every later rule it is as if it were not there ([decision 0123](../docs/decisions/0123-limits-of-a-live-read.md)). There is one exception: the sequence number, the offset and the enqueued time of a message are looked for among all entries, and one that comes twice cannot be used (EVENT-15).
  2. **[decided]** Names that occur more than once are handled next, by EVENT-15, on the entries that are left.
  3. The hub's own fields are taken out for EVENT-2: `x-opt-sequence-number`, `x-opt-offset`, `x-opt-enqueued-time` and `x-opt-partition-key`. `x-opt-sequence-number-epoch`, which only live has, is left out. A record has fields of its own for the first two, so in `SystemProperties` these two names are left out unchecked. No other annotation is
     treated as the hub's.
  4. An annotation named like a field of the properties section goes to EVENT-10. If the section's own value wins, the live reader warns and counts a clash.
  5. Every other annotation follows EVENT-9. That includes `x-opt-kafka-key`, in which the hub gives the key of an event sent through Kafka's endpoint: AMQP binary live and `bytes` in a record, with the same bytes in the seven events measured.

  An annotation's name is an AMQP `symbol`, and gives its exact text. A `string` does too, which AMQP does not allow there. AMQP also allows a `ulong`, which EVENT-21 drops. **[open]** Whether the hub accepts one, and how Capture stores it, is not known.

## What cannot be kept

- **EVENT-13 [settled]. One exception to "the same".** Capture stores a `ulong` from 2^63 on as a negative `long`, and nothing in the record shows it. From the files, that number is
  delivered; from live, the value is dropped. It holds for application properties, and for the annotations that EVENT-12 keeps as annotations. An annotation that fills a field has to fit it (EVENT-10), and the ids have EVENT-11.
- **EVENT-14 [settled]. The event says that something was dropped.** An indicator, given together with the event's properties, is set when a value of the event was dropped. The reader also warns, up to a cap, and never prints a key or a value
  ([decision 0030](../docs/decisions/0030-telemetry-interfaces-and-names.md), point 7).
  - **[decided]** The indicator tells which keys were dropped, but for those that cannot be used (EVENT-21), and the place that each had: the application properties, the annotations, or a field. An annotation that would have filled a field is given
    as that field, since a record cannot tell the two apart. It does not give the original type, which a record does not show.
    The indicator names each dropped key, rather than say only that something was dropped, so that a program can tell a value that the reader dropped from one that was not in the event as it was read. The price is a list that grows with the number of dropped keys; its cost has not been measured.
  - **[decided]** Each dropped value is counted as [decision 0019](../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md), point 7, says. A value dropped under EVENT-15 has the kind `repeated-key`, from both origins, and a stored partition key of the wrong type has `field-type-mismatch`. A value dropped under EVENT-21 has `invalid-value`, or `invalid-key` if its key cannot be used, also if both are wrong.
  - A value that was replaced (EVENT-9) and delivered does not set the indicator. The reader warns and counts it, where it can tell. Warnings and counts are not part of the event, and can differ between the origins.
- **EVENT-15 [decided]. A key that a map holds twice is dropped.** Where the reader sees that the application properties or the annotations of an event, in a message or in a record, hold a key more than once, it drops **every** value of that key,
  with the indicator, which names the key once for its place. The event keeps its place and its other values. The reader looks for repeats before it converts a value. An application property whose value is null is an entry like any other. An annotation whose value is null is passed over before that (EVENT-12), so a null and a value with the same key give the value.
  - **A dropped annotation counts as absent for every later rule.** If `x-opt-kafka-key` is repeated, for example, step 1 of EVENT-17 does not apply.
  - **Some annotation names have a rule of their own, which replaces the general one:**

    | Repeated name | What happens |
    | --- | --- |
    | `x-opt-enqueued-time` | It counts as missing, also if one of the values is null, so the read ends with an error (EVENT-4) |
    | `x-opt-sequence-number`, `x-opt-offset` | In a message, the same (EVENT-5). In a record, left out as always |
    | `x-opt-sequence-number-epoch` | Left out, as always |
    | `x-opt-partition-key` | If step 1 of EVENT-17 applies, left out, without the indicator. If not, dropped as the field `partition-key` |
    | The name of a field of the properties section | If the section of a message sets the field, left out without the indicator, and warned of and counted as a clash (EVENT-12). If not, or in a record, dropped as that field |

  - One annotation beside a field of the section with the same name is no repeat: they are in different places, and EVENT-10 chooses.
  - **The live reader has to see the single entries,** before an AMQP library makes a map of them. Given a repeated key in the application properties, Microsoft.Azure.Amqp 2.7.5 keeps the last value, and AMQP Lite 2.5.5 throws. The map type of the Rust crate serde_amqp 0.14.1 also keeps the last value, by its source.
  - AMQP says that a map with a repeated key is not valid. **Kafka allows a header's name twice,** but the repeat does not reach Spruit: in the one
    event measured, the hub gave only the header's last value, live over AMQP and in Capture. The reader cannot see that there was another, so the event has that value, without the indicator. A Kafka consumer, in the same run, got both.
  - **[open]** Whether the hub accepts a repeated key in an event sent over AMQP, and what it delivers and Capture stores. If live has both entries and Capture only one, the file reader cannot see the repeat, and the two origins can give different events.

- **EVENT-20 [decided]. A message that cannot be read** ([decision 0113](../docs/decisions/0113-a-live-message-that-is-wrong-inside.md)). A message cannot be read if it has too many entries (EVENT-22), or if nobody can tell where one of its parts ends, or what it is:
  - a value runs past the end of the message, or has a type that AMQP does not have;
  - a section comes twice that may come only once, or in the wrong order, or its value has the wrong type;
  - a map has a key and no value;
  - bytes are left after the last value of a map or of a section.

  A value that the common view drops in any case, such as a list, says how long it is, so the reader passes over it without a look inside. The same holds for the sections of a body, whose own values only need the right type. If the properties section has more than AMQP's 13 fields, the reader passes over the rest of that section without a look, and nothing shows it.
  - **The fault is where the reading fails.** If a map gives a wrong count, that is not at the count, but where its entries stop being right. An annotation has come once its value has been read whole. So if the fault is in the value of a second offset, the first one still counts.
  - **The sequence number, the enqueued time and the offset count** if the reader has read each of them whole before the fault, and none of the three came twice up to there. That holds for a fault inside the annotations too. If all three can be used (EVENT-4, EVENT-5), the event is *unreadable*, and the stream yields a gap item in its place ([ITEM-18](stream-items.md#gap-items), "An unreadable event"). If not, the stream ends with the error of the first that cannot be used, in the order of EVENT-5. A gap item that is due for an earlier break comes before the error, and has no *next found* if the event's number or time cannot be used (ITEM-16).
  - **From a record,** nothing of this holds. A fault in a file's format is [the Capture file](capture-file.md#errors)'s.
- **EVENT-21 [decided]. A wrong value and a key that cannot be used** ([decision 0113](../docs/decisions/0113-a-live-message-that-is-wrong-inside.md)). The reader drops them, with the indicator, and the event keeps everything else. This holds for the application properties, the annotations and the fields of the properties section of a message. A body is given as it is, byte for byte.
  - **A value is wrong** if it is a `string` that is not UTF-8, a `symbol` that is not ASCII, a `boolean` that is neither true nor false, or a `char` from D800 to DFFF.
  - **A key cannot be used** if it is not a text, or is a text with wrong contents. A `string` and a `symbol` are both texts, in the application properties and in the annotations alike. If one of each has the same letters, the key is there twice (EVENT-15).
  - **The indicator** then has an entry with the place and without a key. There is one for each place, however many keys it stands for. The count of EVENT-14 has each entry that is lost, once.
  - **The other rules go first.** An offset that is wrong cannot be used (EVENT-5). A wrong partition key is dropped as the field `partition-key`, unless step 1 of EVENT-17 applies. An annotation whose value is null is left out without the indicator, also if its key cannot be used (EVENT-12). A key that comes twice is dropped with all its values, also if only one of them is wrong (EVENT-15).
  - **From a record,** the same is decided for the texts in `Properties` and `SystemProperties`, and comes with the change of both decoders. Until then, [CAP-24](capture-file.md#values) holds, and such a text is a fault of the file.
- **EVENT-22 [decided]. A message with too many entries** ([decision 0123](../docs/decisions/0123-limits-of-a-live-read.md)). The reader takes at most as many application properties of a message, and at most as many annotations, as it takes entries in one map of a record: the limit `map-entries` of [CAP-31](capture-file.md#limits). There is one setting for both sources.
  - **What counts:** every entry of the application properties, and every annotation but `x-opt-sequence-number`, `x-opt-offset`, and one whose value is null. An entry counts also if the reader drops it, or if its key comes twice. What is inside a list or a map does not count.
  - **A message with more cannot be read,** and the rest is as EVENT-20 says: a gap item in the event's place, or an error if the sequence number, the enqueued time or the offset cannot be used. The reader looks for these three in all annotations, also beyond the limit. It keeps no more entries than the limit allows.
  - **If the message is also wrong inside,** the stream is the same, whichever the reader meets first. The log says which one it met, and for the limit its name and its value.
  - **From a record,** nothing of this holds. A record over the limit ends the read (CAP-31).

## When two events are the same

- **EVENT-16 [decided].** Two readings of an event are the same when every field of the common view, except the offset, is present in both or in neither, and equal: strings and bytes byte for byte, a `long`
  by value, and a `double` by its 64 bits. No body is not the same as an empty one. The order of a map's entries does not count, and nor does the order of the dropped keys. The offset does not count here: the output can leave it out, and on a hub with a second region, Capture's file and the hub can give one event two offsets ([decision 0098](../docs/decisions/0098-when-only-the-offset-differs.md)). The reader's own checks of continuity come first. They compare the sequence number, the enqueued time and the offset alone (EVENT-5): if of these three only the offset differs, the two events are a *probable match*. The step from one blob to the next looks at the numbers alone ([ITEM-18](stream-items.md#gap-items)). After a match, also a probable one, the reader compares the rest of the two readings as this rule says, and warns if something else differs. If it cannot read one of the two (EVENT-20), it leaves that out. After a resume it has no earlier copy to compare, and skips that.
  - **[decided]** The 64 bits count for a NaN too, payload included: Capture kept the payload in the four cases measured, as a `float` and as a `double`, in a property and in an annotation.
  - The lists of dropped keys count too. Apart from the offset, the only difference allowed is the one described in EVENT-13: a value dropped live as a `ulong` from 2^63 on, which the files give as the `long` with the same 64 bits. Only that one entry, in its place, and its entry in the list are then left out of the comparison
    ([decision 0019](../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md), point 14).

## Canonical form

These keys join `seq`, `enqueued`, `merge_time` and `origin` inside each `event` object of the [canonical form](stream-items.md#canonical-form) **[decided]**:

| Key | Value |
| --- | --- |
| `partition_key` | string, or `null` when there is none |
| `offset` | string, or `null` when the output leaves it out |
| `body` | the bytes in base64, or `null` when there is no body. An empty body is `""` |
| `properties`, `annotations` | an object from key to value |
| `fields` | an object from a field's hyphenated name to its value. The names are `message-id`, `user-id`, `to`, `subject`, `reply-to`, `correlation-id`, `content-type`, `content-encoding`, `absolute-expiry-time`, `creation-time`, `group-id`, `group-sequence` and `reply-to-group-id` |
| `dropped` | an array of the dropped keys, each an object such as `{"place": "property", "key": "price"}`. The place is `property`, `annotation` or `field`; a dropped partition key (EVENT-17) is the field `partition-key`. Each pair of place and key is there once. The key is `null` for one that cannot be used (EVENT-21). Sorted by the UTF-8 bytes of the place, then of the key, with `null` before every text; empty when nothing was dropped |

- **Names are kept as they are:** the names in `properties` and `annotations` exactly, and those in `fields` with AMQP's hyphens. The rule that keys are `snake_case` is for the names that the form itself defines.
- **A `long`** is a JSON integer in the range of a signed 64-bit integer, with no fraction or exponent, and is never read through a floating-point number.
- **A value names its kind,** so that `1` and `"1"` cannot be confused: `{"long": 1}`, `{"string": "1"}`, `{"bytes": "AQI="}`, `{"null": null}`. A `double` is written as its 64 bits in
  hexadecimal, `{"double": "3fb99999a0000000"}`, because JSON has no NaN, no infinity and no dependable negative zero. A user id is `bytes` and a group sequence is a `long` (EVENT-10). A creation or expiry time is `{"time": "2026-12-20T10:00:00.000Z"}`, in the form that
  [Stream items](stream-items.md#canonical-form) gives for times. A timestamp in a property or an annotation is a `string`, with its seven digits (EVENT-9).
- A golden merge case may leave these keys out, since the merge does not look at them. The rule: a case states all of them for an event or none of them, and none means that the case says nothing about them, not that they are empty. The comparison then leaves them out of the actual event as well. Examples on other pages may leave them out too.

```jsonl
{"event": {"seq": 41, "enqueued": "2026-12-17T22:21:14.123Z", "merge_time": "2026-12-17T22:21:14.123Z", "origin": "files", "partition_key": null, "offset": null, "body": "aGk=", "properties": {"retries": {"long": 2}}, "annotations": {}, "fields": {"message-id": {"string": "42"}}, "dropped": [{"place": "property", "key": "price"}]}}
```

## Open points, and what each waits for

| Point | Rule | Waits for |
| --- | --- | --- |
| What the hub and Capture do with an annotation whose name is a `ulong`, and with what EVENT-20 and EVENT-21 describe | EVENT-12, EVENT-20, EVENT-21 | No run is planned |
| A repeated key in an event sent over AMQP | EVENT-15 | No run is planned |
| More kinds of AMQP value bodies, and more sequence bodies, from both origins | EVENT-6 | No run is planned |
| What Capture stores for a signalling NaN sent as a `float` | EVENT-9 | No run is planned |
| How the Arrow adapter gets its other columns | EVENT-19 | The design of the adapter |
| The event's type in a group with several brokers | EVENT-19 | The connector interface, when a second connector exists |
