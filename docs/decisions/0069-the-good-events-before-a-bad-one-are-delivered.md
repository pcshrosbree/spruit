# 0069. The good events before one that stops the read are delivered

> *A Capture file can be sound as a file and still hold an event that Spruit cannot use: it has no usable enqueued time, its offset is empty, or its sequence number does not rise. Such an event ends the read with an error. The good events stored before it are delivered first, also those in its own block. Nothing after it is delivered.*

- **Status:** Superseded in part by [0183](0183-which-failure-ends-a-live-read-after-a-silence.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issues:** [#19](https://github.com/pcshrosbree/spruit/issues/19) and [#16](https://github.com/pcshrosbree/spruit/issues/16)

## Context

A Capture file stores its events in blocks. [Decision 0041](0041-nothing-of-a-faulty-block-is-delivered.md) says that a normal read delivers nothing of a block in which it finds a fault. Its reasons and examples are about decoding: bytes that do not follow the format, or a limit that is passed.

**Three faults can be found later,** in a block that was decoded without an error:

- an event has no usable enqueued time ([EVENT-4](../../spec/event-model.md#fields));
- an event has no usable offset ([EVENT-5](../../spec/event-model.md#fields));
- an event's sequence number is not greater than that of the event before it in the file ([decision 0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md), point 4).

Each ends the read with an error. Decision 0041 does not say explicitly whether it holds for them too, or which fault counts if there are several. The shared test cases need both answers, and both languages have to give the same ones.

## Decision

1. **The good events before the one at fault are delivered, and then the read ends with an error.** That includes those in its own block. The event at fault is not delivered, and neither is any event after it, in that block or later. As always, only events that are due in this read count: those before its start are not delivered. This holds for a partition's read and for both ways to read one file in memory. In a group, [MERGE-17](../../spec/merge.md#items-of-the-merged-stream) says which of the events delivered by the partition's read the merged stream still releases.
2. **A block that cannot be decoded still gives nothing.** Decision 0041 stands, and so does its rule that a whole block is decoded before any of its events is delivered. The fault that it speaks of is one that keeps the block from being decoded, or a limit. For the three faults, in a block that was decoded without an error, point 1 counts. It does so whether Spruit's own decoder or a replacement decoded the block, and it answers for them what decision 0039 left open in its point 4.
3. **The error says where to look.** For these three faults it gives:
   - the file, if its name is known and may be given, the block, and the event's place in it and sequence number;
   - what is wrong;
   - the sequence number of the last event that this read delivered, if there is one. In a group, that is the last one that the partition's own read delivered, and the merged stream may have given it up without releasing it.

   It holds nothing of an event's contents.
4. **If there are several faults, the first block that has one decides,** in the order of the file. Within that block, both languages choose in this order:
   - If the block cannot be decoded, that error counts, also when an earlier event in the block could not have been used. Which error Spruit's own decoder gives, CAP-2 and CAP-32 say.
   - Otherwise the first event at fault counts, in the order stored.
   - In one event, the sequence number comes first, then the enqueued time, then the offset.
5. **A partition's checkpoint can hold the good event just before the one at fault, inside the same block.** It is an ordinary checkpoint. If a restart finds that good event in the unchanged file and goes on right behind it, it looks at the next event *stored*, and not at the next higher number. So it meets the event at fault at once, also when what is wrong is its number, and ends for the same reason without delivering anything. This time the error names no last delivered event.
6. **A live read does the same for a message that EVENT-4 or EVENT-5 stops it at:** one whose sequence number, enqueued time or offset is missing or cannot be used. The good events that are due before that message are delivered first. In one message the number comes first, then the time, then the offset. The rules for starting, reconnecting and changing the source stay as they are.

## Consequences

- **A program that reads one partition or one file gets every good event that is due before the fault.** A person who looks for the cause finds it right after the last delivered event.
- **Some of the delivered events may be wrong.** A block has no checksum. A time or a number that cannot be right can be a sign of damage, and then the events beside it may be damaged as well, although they look right.
- **A note for a format of our own.** Spruit only reads Capture's files, so it cannot give their blocks a checksum. If Spruit ever has a format that it both writes and reads, it should probably offer a checksum or another check on each block. That would be opt-in: a program would choose it, and it would not always be on. Such a check could help a reader to detect damage, and to recover the events of other blocks. This is no plan for such a format.
- **The same damage can give different results.** If it makes the block undecodable, nothing of the block is delivered. If it only makes one event unusable, the events before that one are. Which it is depends on the bytes that were hit. The two kinds of error tell a program which one it met.
- **The sound events after the one at fault are not delivered.** If the hub no longer has them, some may be out of reach for every normal read.
- **A restart does not get past the event at fault,** as long as it reads that event again. One that goes on in the hub may.
- **How an implementation finds the fault is free.** It can check a decoded block as a whole or event by event. The partition's or the file's stream is the same.
- **The plain call for a file in memory cannot simply return a list, and raise an error in its place.** The good events would be lost. What form it has stays open ([#30](https://github.com/pcshrosbree/spruit/issues/30)).
- **The specification says it** at CAP-3, CAP-34, EVENT-4 and EVENT-5. Shared test cases show it for each of the three faults in a file, and for two of them in one event or one block. They do not show a live read or a restart. A case in which the decoder finds a fault as well comes with the cases for faults in a file (#19).

**Not settled here:**

- **A file whose first sequence number is no greater than the last one of the file with events before it.** What a partition's read does then is a question of its own ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
- **Which events the reader has to check when it looks for a start or confirms a position.** That includes whether a read can start behind the event at fault, in the same block, and so pass over it. It also includes what happens if the event at fault is in the source that the reader only checks, and not in the one that it reads, and which of two events a restart finds if both have the checkpoint's number, offset and time.
- **A live message with a usable sequence number that does not rise.** After a reconnect, that can be in order: ITEM-18 says what the reader does with the event that it asked for, a mismatch included. What follows outside those checks is open.
- **Whether such a fault calls for a gap item before the error** ([#27](https://github.com/pcshrosbree/spruit/issues/27)). A gap that a check has already found, with both sides known, comes first in any case (EVENT-5).
- **What a recovery read does with such a block.** [#147](https://github.com/pcshrosbree/spruit/issues/147) plans a separate read for somebody who wants what is left of a faulty file.

## Alternatives considered

- **Hold back the whole block,** as for one that cannot be decoded. The same damage would then give the same result, whoever notices it, and no event beside a doubtful one would be delivered. But the program would lose good events that the reader has in hand. A live read has no blocks, so it would need another rule.
- **Leave out the event at fault, and go on.** The program would miss an event. The rules for the time and the offset already refuse that.

## References

- [Decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md), point 3: an event without a time in milliseconds stops the read.
- [The Capture file](../../spec/capture-file.md): CAP-2 on the order of a decoder's checks, CAP-3 on what comes before a fault, CAP-32 on limits.
