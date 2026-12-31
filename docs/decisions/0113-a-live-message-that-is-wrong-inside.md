# 0113. A live message that is wrong inside

> *Whoever may send to a hub decides what stands in a message. If Spruit can't read a live message at all, a gap item comes in the event's place, and the program's rule for gaps decides whether the read goes on. If only one value or one key is wrong, that one is dropped and the event comes. The second rule holds for Capture's files too, and comes there with the code.*

- **Status:** Superseded in part by [0123](0123-limits-of-a-live-read.md) and [0189](0189-an-unreadable-event-can-be-the-place-of-a-read.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0019](0019-event-fidelity-across-capture-and-the-hub.md) (point 7), [0045](0045-the-event-model.md) (points 6 and 7) and [0069](0069-the-good-events-before-a-bad-one-are-delivered.md)
- **Issue:** none

Spruit reads nothing from a hub yet, so "Spruit does" means the design.

## Context

**The specification says what each AMQP type becomes, and not what follows if the bytes are wrong.** For a file, a fault in the format ends the read. Somebody can mend a file or put a sound copy in its place. Nobody can mend a message in the hub. If it ended the read, one sender could stop every reader of the partition, again after each restart, until the hub removes the event.

*For example,* a message has the number 201. Its annotations are sound, and then a property's text claims more bytes than the message has. Nobody can tell what comes after it.

**Nobody has measured** whether Event Hubs accepts such a message, delivers it, or what Capture stores for it.

## Decision

### A message that can't be read

1. **A message can't be read if nobody can tell where one of its parts ends or what it is:** a value runs past the message's end or has an unknown type; a section comes twice that may come only once, or in the wrong order, or with a wrong shape; a map has a key and no value; or bytes are left after a map's or a section's last value. A list or another value that Spruit drops anyway says how long it is. So Spruit passes over it and doesn't look inside. If the properties section has more than AMQP's 13 fields, Spruit passes over the others too, and nothing shows it.
2. **If its number, enqueued time and offset can be used, a gap item comes in its place,** with the reason `event-unreadable`. The three count if each was read whole before the fault, and none of them came twice up to there. That holds for a fault inside the annotations too. The fault is where the reading fails: if a map gives a wrong count, that is where its entries stop being right. If one of the three can't be used, the read ends with an error, as before (0069).
3. **The item comes where the event would have come, and only then.** If Spruit meets such a message only in a check, there is none. If a read goes on *after* it, from a checkpoint, there is none either.
4. **The item names the event** in a field of its own: its number and its enqueued time. Its *last known* is the last event that the stream has given out, if there is one, and it has no *next found*. The partition's stream gives it at once, and doesn't wait for a later event.
5. **It stands for this one event alone.** Several such messages in a row give one item each. No other gap item covers it, and it covers no other break. Other gap items for the same place come before it, and can name this event as their *next found*. If the reader remembered this very event from a check, it forgets it with this item.
6. **The place of the read doesn't move.** The last event given out stays the one behind which Spruit goes on, and no checkpoint names the unreadable one. Spruit remembers the number and the time of the last one that it has reported. In the same stream, it doesn't report one again that has neither a higher number nor a later time, also if it opens the hub again. If the hub's numbers have begun anew, the times are later as a rule, so the new item comes. If the hub's clock went back, an item can come twice.
7. **The program's rule for gaps decides,** as for every gap. With `Gaps.Stop`, the read ends there, and again after each restart that meets the event. With a function, the program can let this reason pass and stop at others.
8. **In every comparison by number, time and offset, the event counts like any other.** So Spruit can find its place at it, and it shows that the hub has something later. The two copies' other contents are not compared, and the event has no part in the merge time.
9. **If the read goes over to the files, it goes on behind the last event given out, as always.** If they hold the event that was unreadable in the hub, it comes then.
10. **For files nothing changes here.** What follows from a fault in a file's format stays as it is (0070, [ITEM-19](../../spec/stream-items.md#starts-and-resumes)).

### One wrong value

11. **Spruit drops a value whose contents are wrong, and the event comes,** with the key among the dropped ones. That is a text that isn't UTF-8, a symbol that isn't ASCII, or a boolean that is neither true nor false. It holds for the application properties, the annotations and the fields of the properties section. A body stays as it is, byte for byte.
12. **A `char` from D800 to DFFF is dropped too.** It is half a character.
13. **The older rules about which entry counts go first** (EVENT-10, EVENT-12, EVENT-15 and EVENT-17). For example, a bad offset can't be used, and ends the read. A bad partition key is dropped as the field `partition-key`, unless the event has a Kafka key, which makes Spruit pass over it. An annotation whose value is null is left out without a word, also if its key can't be used. And if a key comes twice, all its values are dropped, also if only one is wrong.

### A key that can't be used

14. **An entry whose key isn't a text, or is a text with wrong contents, is dropped,** in the application properties and in the annotations. A string and a symbol both count as texts, in both places. If both have the same letters, the key is there twice.
15. **The list of dropped keys then has an entry with the place and no key.** There is one such entry for each place, however many keys it stands for.
16. **The metric counts each loss once.** If key and value are both wrong, that is one unusable key. A list or a map as a value counts as before, also if its own count is wrong.

### Files

17. **Points 11 and 13 to 16 hold for Capture's files too,** for the texts in `Properties` and `SystemProperties`. They come with the change of both decoders and of the shared cases that refuse such a file today. Until then, such a text is a fault of the file. In a file's header, or in a record's own `Offset` or `EnqueuedTimeUtc`, a wrong text stays one.

### Names

| | .NET | Rust | Specification, logs and metrics |
| --- | --- | --- | --- |
| The gap's reason | `GapReason.EventUnreadable` | `GapReason::EventUnreadable` | `event-unreadable` |
| The event that it names, only with this reason | `gap.UnreadableEvent` | `unreadable_event` | `unreadable_event` |
| A dropped key without a name | `DroppedKey.Key` is null | `key` is `None` | `"key": null`, sorted before every text |
| Kind of a dropped wrong value | | | `invalid-value` |
| Kind of a dropped unusable key | | | `invalid-key` |

In Rust, `DroppedKey` is marked so that it can get another field later.

## Consequences

- **Most such messages no longer stop every reader for good,** if the programs let this reason pass. A program that stops at every gap still stops there, until it is told to go past.
- **Some still do:** those in which the fault comes before the number, the time and the offset. That is so if the message's header can't be read, or if its annotations stand in the wrong place. Then the read ends, again after each restart, until the hub removes the event. We don't know whether a hub ever delivers one.
- **A program that lets every gap pass loses the event.**
- **In a merged stream, the item can come late,** like every gap item: only once the event before it has been released. If the program cancels before that, it doesn't come.
- **A fault in Spruit's own decoder shows as gap items,** and not as an error.
- **Files and hub can differ:** one may give an event that the other can't. Invariant 8 promises that one event looks the same from both, and not that both can read every event.
- **A damaged file can show as a dropped value,** and no longer as an error, if the damage hits only the letters of one text.
- **A program sees that something had no usable key,** and not what it was.

**Not settled here:** what follows if a message goes beyond one of Spruit's own limits, such as the number of its properties. The limits come with the live reader.

## Alternatives considered

- **End the read, as for a file.** One message would stop every reader of the partition.
- **Go on behind a bad block of a file too.** The sound events of the block would be lost with the bad one.
- **Put U+FFFD in place of wrong bytes.** Two different texts can become the same, and the program gets a value that nobody sent.
- **Drop the whole event for one wrong value.** The program would lose it for a property that it may never look at.
- **Turn a number that is a key into a text.** It can meet a real key with that text.
- **Say in the list why each value was dropped.** A file doesn't always show why, so the lists of one event could differ between files and hub.
- **An empty text for a missing key.** An empty text is a valid key.
