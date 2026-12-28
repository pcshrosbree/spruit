# 0045. The event model

> *This record settles the questions about an event that decision 0019 left to the event model, and how events sent through Kafka's endpoint or over HTTPS are read. The partition key of a Kafka-sent event comes from its Kafka key. An event without a usable time or offset
> ends the read. The core knows three things of an event, a position, a time and a body, and a stream's type names the type of its events, so that a program has all the other fields too.*

- **Status:** Superseded in part by [0123](0123-limits-of-a-live-read.md)
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issues:** [#16](https://github.com/pcshrosbree/spruit/issues/16), [#33](https://github.com/pcshrosbree/spruit/issues/33)

## Context

[Decision 0019](0019-event-fidelity-across-capture-and-the-hub.md) says that an event has a common view, the same whether it was read from a Capture file or live from the hub. It left points to the event model, and its promise covers only events
that were sent over AMQP. [Decision 0013](0013-mixed-broker-groups-through-connectors.md) says that the event type shared by all brokers holds only the fields common to them, and does not list the fields.

In December 2026 one run on one Standard namespace sent ten events through Kafka's endpoint and one over HTTPS, and read each live over AMQP and from Capture. Between the two readings:

- **The sequence number, offset, enqueued time in milliseconds, body and application properties agree,** once decision 0019's conversions are applied.
- **The Kafka key agrees.** It is the annotation `x-opt-kafka-key`, with the same bytes in both.
- **The partition key does not.** Live, each of the seven events with a Kafka key also has the key as text, in `x-opt-partition-key`. Capture stored that for none of them. For the one key that was not valid UTF-8, the text has replacement characters, so different keys can
  give the same text.
- **Of a header that was sent twice,** both readings have only the last value.

## Decision

[The event model](../../spec/event-model.md) states the rules. These are the ones that no earlier record holds.

1. **Decision 0019's promise also covers events sent through Kafka's endpoint and over HTTPS,** for what that run measured, with the rule of point 2.
2. **The partition key of an event with a Kafka key is that key, read as UTF-8,** from both origins. The sign of such an event is a binary annotation `x-opt-kafka-key`, whoever set it. If the bytes are not valid UTF-8, the event has no partition key, and nothing counts
   as dropped: the key's bytes are among the annotations (EVENT-17).
3. **An event without a usable enqueued time or offset, or a live one without a usable sequence number, ends the read with an error.** The reader never falls back on `EnqueuedTimeUtc`, which had whole seconds only in every file seen (EVENT-4, EVENT-5). Offsets are compared as exact strings.
4. **The common view does not say which kind of AMQP body an event had,** because a record does not show it (EVENT-7). No body and an empty one stay different, and several data sections are joined in order (EVENT-6).
5. **A sender's annotations have a map of their own,** apart from the application properties (EVENT-2).
6. **The "dropped" indicator tells which keys were dropped, and where each was:** a property, an annotation or a field (EVENT-14).
7. **If the reader sees a key twice in one map, it drops every value of that key,** with the indicator, before any other rule looks at one of them (EVENT-15). Such drops are counted as `repeated-key`, a kind that decision 0019 did not have.
   EVENT-15 has rules of their own for a few names. A field that the reader needs then counts as missing (point 3), and an annotation that would lose anyway, to a field of the properties section or to a Kafka key, is left out without the indicator.
8. **Each field of the properties section takes one stored form** (EVENT-10). A creation or expiry time in any other form than the one that Capture writes is dropped.
9. **Two `double` values are the same if their 64 bits are,** a NaN's payload included (EVENT-9, EVENT-16).
10. **The core's event has a position, a time and a body.** This fills in decision 0013. The core passes on the connector's whole event, so its other fields reach the program (EVENT-18, EVENT-19).
11. **The type of a stream's items names the type of its events,** as in `StreamItem<TEvent>`, in .NET and in Rust (EVENT-19). Names and exact forms are settled with the public types.

## Consequences

- **A replay and a live read give the same partition key** for an event with a Kafka key, as long as Capture and the hub give the same bytes, as they did for the seven events measured. It is never a damaged text.
- **A Kafka key that is not text gives a partition key only by chance.** The number 1 in eight bytes is valid UTF-8, and 128 is not. A program that reads such events uses the annotation, and the documentation has to say so.
- **One event without a usable time stops its partition,** and with it the merged stream of its group. A restart that reads the same event fails again.
- **A value lost before Spruit sees it leaves no sign,** as with the first of two Kafka headers with one name.
- **The Arrow adapter needs more than the core's three fields** for its other columns. How it gets them is still to be designed.
- **In C#, every kind of item carries the event's type,** a watermark and a gap too, because a class without the parameter cannot be a `StreamItem<TEvent>` for every `TEvent`. Partitions and groups name it as well. In Rust only the enum and the batch need it.
- **For a group with several brokers,** the event's type is still to be settled, with the connector interface ([decision 0007](0007-connector-interface-stays-internal.md)).
- **The evidence for Kafka and HTTPS is one run** with one Kafka client. Capture can change what it stores, as decision 0019 says.

## Alternatives considered

### The partition key of a Kafka-sent event

- **None, from either origin.** This is simple, and the same for every kind of key. But a live reader gets a partition key from the hub, and a program that groups events by it would find none for all its Kafka senders.
- **As each origin has it.** The live event has a partition key and the stored one has none. Invariant 8 would need another exception, a replay would differ from the live read, and the comparison at the seam would warn whenever it meets such an event.
- **The hub's own text, rebuilt from the bytes, replacement characters included.** Spruit would have to copy the hub's treatment of every invalid sequence, of which one has been measured, and different keys could give one partition key.

### An event without a usable time

Using `EnqueuedTimeUtc` could give one event two times, one from each origin, and the merge order comes from that time.

### A key that a map holds twice

Ending the read would let one malformed event stop every partition of a group. Keeping the last value would lose the other in silence.

### More fields in the core's event

A list of names with bytes could hold both Event Hubs' properties and Kafka's headers. But a number from Event Hubs would arrive as bytes to decode, and the two are not the same thing. If the types are made so that they can grow, a field can be added to the core later without breaking a program; one cannot be
taken out.

### A `StreamItem` without the event's type

In .NET, a program could name the type where it handles a batch, as in `case EventBatch<EventHubsEvent> batch`. The other kinds of item would stay simple. But a program that names the wrong type would get no batch and no error, and so would miss events in silence. In
Rust, an event that borrows from its batch cannot be cast through `Any`, which needs a `'static` type.

## References

- [The event model](../../spec/event-model.md).
- [Decision 0013](0013-mixed-broker-groups-through-connectors.md): groups with several brokers.
- [Decision 0019](0019-event-fidelity-across-capture-and-the-hub.md): the common view and the native view.
- [Decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md), point 3: what the reader needs from each event.
