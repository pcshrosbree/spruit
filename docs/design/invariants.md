# Core model and invariants

> *Fourteen numbered rules that the rest of the design follows. They cover reading a partition as one stream across Capture blobs and the live hub: continuity checks, gap reporting, watermarks, merge order and the delivery guarantee. Changing a rule, or working around one, needs the maintainer's agreement and a decision record.*

> **Status:** design, built in part. The [roadmap](../../ROADMAP.md#where-to-start) says what exists. Each part has to keep the rules that concern it.

These rules are design decisions, not implementation details. Changing a rule, or working
around one, needs the maintainer's agreement and a [decision record](../decisions/README.md).

The numbers are stable. Cite an invariant by its number, for example "invariant 4".

1. **Partition source.** The unit of reading is one partition: namespace, hub and partition
   id, with its own credentials and, if the program says that the hub has Capture, its own Capture location and blob name format
   ([decision 0063](../decisions/0063-a-hub-without-capture.md)).
2. **Position.** A position marks the last event delivered from a partition. Its connector
   defines its type and order; the core can order the positions of one partition without
   interpreting them. For Event Hubs it is the event's sequence number. It does not record
   whether the event came from a Capture blob or from the hub over AMQP, so the same checkpoint
   works with either ([decision 0029](../decisions/0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)).
3. **Sequence numbers increase within one history of a partition but may have holes.** Never require
   `last + 1`. Use sequence numbers as positions, and compare them by order or equality.
   Never use the size of a jump to count events, to decide continuity or to change what
   the reader does. It may only inform a warning or telemetry, where an invariant or an
   accepted decision record allows that
   ([decision 0028](../decisions/0028-what-sequence-numbers-may-be-used-for.md)). There are three exceptions, where the question is only whether a step is
   exactly one, or larger: between two Capture blobs that follow each other (invariant 6), and from the event that a checkpoint is after to the next one,
   when the first is in no blob that can be read (invariant 5). The third is a read that uses the hub: at a larger step in the live stream, or if the read's first event, from the hub or from a file, has a higher number than the wanted one, the reader asks what the hub still holds, and the answer decides
   (decisions [0161](../decisions/0161-a-second-question-to-the-hub-at-a-start-at-a-number.md), [0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md) and [0164](../decisions/0164-a-start-at-a-number-in-the-files-and-the-hub.md)). A partition has more than one history if its numbers begin again, as when a hub was deleted and made again under the same name.
   Between two histories, a greater number does not mean a later event. Within one read of a partition, the numbers still only rise: the read ends where they do not
   ([decision 0097](../decisions/0097-capture-files-can-hold-two-histories.md)).
4. **Continuity is checked by overlap.** When moving from blob to AMQP, open the receiver at the
   last delivered sequence number, inclusive. If the first event returned is that same event
   (sequence number, offset and enqueued time all match), the stream is continuous. Drop the
   duplicate and carry on. If only the offset differs, it is probably the same event: drop it and carry on too,
   after a gap item that says that this is unproven. If the first event returned has a later sequence number, the
   reader has not found its place in the hub. Usually the event has aged out, but the answer does not prove that.
5. **The same rule in reverse, from AMQP to blob.** When falling back from AMQP to blob, find
   the last delivered event in that partition's blobs: a record whose sequence number, offset
   and enqueued time all match it, or, with the gap item of invariant 4, one that differs only in its offset. Then continue from the next record
   ([decision 0029](../decisions/0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)). A resume makes the same check.
   If a blob that can hold the record is in the archive tier or damaged, [decision 0076](../decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) applies. A resume *after* an event then goes on without a gap item if one of
   two things shows that no event is missing. Either the next event has exactly the next number, or no blob has a later event and the hub confirms the
   checkpoint's event as its newest, with all three fields the same. In the first case, nothing confirms that the checkpoint belongs to this history of the partition.
   If only the offset differs in the hub's answer, the resume goes on too, with the gap item of invariant 4.
   Otherwise the read ends with the blob's error, unless the program has chosen beforehand to go past such a blob, with a gap item. On a resume *after* an event,
   a read of files only also goes on without a gap item if it has passed the event's place without finding the event and without a fault in a blob that it needs, and the next event has exactly the next number and is the first in its blob. In a read of files only, none of this applies if the files show another history: the read ends ([decision 0097](../decisions/0097-capture-files-can-hold-two-histories.md)). There, an event with exactly the next number always has to be the first in its blob ([decision 0139](../decisions/0139-the-next-event-has-to-be-the-first-in-its-file.md)). In all other cases the usual rules hold.
6. **Blob to blob is checked by the step in the numbers.** There is nothing to overlap between consecutive blobs. If the first
   event of the next blob that holds events has exactly the last number plus one, no event is missing between them, since numbers
   rise. If it has a higher number, the reader cannot rule out that events are missing, and the stream has a gap item for it (invariant 7). It does not matter
   how much higher. What is missing before the event with which the comparison begins, or after the last blob, does not show. All this is for one history of the partition: the step can't show whether the next blob belongs to the same one
   ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)).
7. **No break that the reader notices is silent.** If its checks cannot establish continuity where the stream goes on, the
   consumer receives a gap item, unless an earlier one covers the break, or the stream ends with an error.
   [ITEM-18](../../spec/stream-items.md#gap-items), [ITEM-19](../../spec/stream-items.md#starts-and-resumes) and [ITEM-22](../../spec/stream-items.md#what-is-not-an-item) have the exact rules.
   The checks hold within one history of the partition. They cannot show what is missing before the start of a first read,
   what a jump inside a blob means, or every new history. At a jump in a live read, the reader asks the hub (invariant 3). The item carries the known bounds of the break and the reason.
   In a merged stream it keeps its place among its partition's items: the consumer receives it
   before any later event of that partition. If the stream ends with an error, the consumer first receives every
   gap item that the merge has received. One that the merge has not received does not come in that run. While
   the event before it is held back, the gap item waits too, under the *wait* policy without limit
   if another partition stays idle ([decision 0031](../decisions/0031-a-gap-item-waits-in-its-place.md)).
8. **One event, a common view.** An event has a common view, and an event read live may also have
   a native view. For the storage mappings that
   [decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md)'s promise covers,
   the common view is the same whether the event was read from a blob or over AMQP, apart from its
   origin flag, its offset, which can differ with a second region, and the one exception that decision names, an unsigned 64-bit property above the
   signed maximum. The reader never uses the native view to decide order, de-duplication,
   continuity or checkpoints. See [Fidelity](reader.md#fidelity).
9. **Stream items are a union.** A stream yields event batches, watermarks (see invariant 10),
   mode changes and gap items. A mode change tells the consumer that the reader has switched
   between blobs and AMQP. It is informational; a consumer may ignore it.
10. **Watermarks.** A watermark at time W is a promise that the partition will deliver no
    further event whose merge time is before W. An event's *merge time* is the greatest enqueued
    time among the event and the events before it that its partition's stream has admitted in
    this run, starting on a resume from the seed that
    [decision 0026](../decisions/0026-merge-time-is-a-running-maximum.md) gives the checkpoint. It
    is the event's own enqueued time unless an earlier event was enqueued later. The watermark of a
    merged stream promises that it will deliver no further event whose *release time* (invariant 11)
    is before W.
11. **Deterministic merge.** A merged stream orders events by release time, then
    by the id of the partition source (invariant 1), then by sequence number. An event's *release
    time* is its merge time (invariant 10), unless its group has carried on through a stall of its
    partition. Then it is the earliest time, not before the merge time, that puts the event after the
    last one released and is not before a watermark that the merged stream has yielded
    ([decision 0033](../decisions/0033-a-group-that-carries-on.md)). Apart from that, watermarks only decide
    when an event may be released, never the order. Replaying from blobs, from the same checkpoints
    (their positions and merge times) over the same events, therefore yields the same order as
    reading live, unless the group carries on through a stall.
12. **Cross-hub order is approximate.** Enqueued times come from different brokers' clocks.
    The merge is deterministic, giving the same order on every such replay, but across hubs that
    order may not match the real order of events.
13. **Backpressure end to end.** Every buffer is bounded. A slow consumer stalls the reader and
    never causes unbounded memory growth or dropped events. The hub can still remove events that a slow consumer has not fetched yet. The reader says so when it can tell (invariant 7).
14. **Delivery guarantee.** At least once from the last stored checkpoint, within one history of the partition and with
    the limits of invariant 7: a restart goes on from that checkpoint, and events delivered since may be delivered again.
    Within one read of a partition, sequence numbers only rise, so none is delivered twice. The consumer has to help: a
    checkpoint may be saved only when the work for every event up to it is safe ([decision 0105](../decisions/0105-what-spruit-promises-about-delivery.md)).

**With a decoder that is not Spruit's own,** Spruit applies these rules to the events that the decoder gives. Invariants 7,
8 and 14, and the same order on a replay in 11, then hold only if those are the events in the file. Invariant 13 does not
cover memory that the decoder takes for itself. Spruit cannot check either
([decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).

## What the invariants take for granted

> *The design relies on this, and we found no page of Microsoft's that states any of it in full. It rests on our runs, and in one line on what was seen in production. Within one history of a partition, our runs contradicted only one line: that Capture writes every event.*

| Assumption | If it fails | Where we saw it |
| --- | --- | --- |
| Within one history, a sequence number belongs to one event for good | Spruit can pass over events without a report. Where it compares all three fields, another time shows it. If only the offset differs, it usually takes the two for one event. [Decision 0098](../decisions/0098-when-only-the-offset-differs.md) says when a gap item reports that, and which cases are open | [Geo-replication run](../../spikes/results/geo-replication-run.md#lost-events-and-reused-numbers): events that were not lost kept theirs |
| An event has the same number and time in a file as on the hub. The offset may differ ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)) | Another time: a needless gap item or error. Another number: events can be skipped or repeated without a report | [The same run](../../spikes/results/geo-replication-run.md#captures-files-and-readers-have-different-offsets) |
| Within one history, files follow each other in the order of the date and time in their names, then of the number at the end, and their events' numbers rise | The read ends with an error where they don't rise. A search for a start can pass over events without a report | [Spike C](../../spikes/results/spike-c.md#from-one-capture-file-to-the-next) for date and time, [Capture files run](../../spikes/results/capture-files-run.md#several-files-with-the-same-second) for the number at the end. After forced promotions, [numbers fell between files of different histories](../../spikes/results/geo-replication-run.md#what-capture-did) |
| File names have the forms that we saw, also for several files of one second | A file can be left out, sometimes without a warning, or be taken for one of another partition or time | [Capture files run](../../spikes/results/capture-files-run.md#several-files-with-the-same-second), [Data Lake run](../../spikes/results/data-lake-run.md#several-files-with-the-same-second-in-another-format) |
| A number that is missing inside a file or in the live stream was skipped by the hub, or the hub is [compacted](known-limitations.md#a-compacted-hub-not-tested) and has removed the event. In the live stream, the hub can also have removed it by age; the reader asks for that ([decision 0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md)) | An event is missing, and usually nothing reports it | [Platform facts](platform-facts.md#observed-behaviour-not-in-the-documentation): numbers were skipped in production. [Spike C](../../spikes/results/spike-c.md#enqueued-times-and-sequence-numbers) saw no skip. We have not tested a compacted hub |
| Capture writes every event that the hub accepted since Capture was enabled, if the hub still keeps it when Capture gets to it | A jump inside a file alone gives no gap item. If the reader remembers an event that it would skip, it reports the break, unless an earlier item covers it. If the numbers rise by more than one from one file with events to the next, that gives a gap item, unless an earlier one covers it. A hole behind the last file shows only if the hub has named a later event | [Capture files run](../../spikes/results/capture-files-run.md). But values of three rare types [stopped it for a partition](known-limitations.md#the-capture-stall) |
| The hub's answer about its newest event is current | On a resume after an event, an old answer can make Spruit pass over a file that can't be read and that holds later events. It can also notice a stall of Capture late, or not at all. A start can end with an error, and a live read can give a needless gap item (decisions [0161](../decisions/0161-a-second-question-to-the-hub-at-a-start-at-a-number.md) and [0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md)). While a live read hears nothing, an old answer that still names the last event hides that later ones have come and gone, until a newer answer or the next event comes ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)) | [Hub run](../../spikes/results/hub-run.md#a-partitions-range-over-amqp): three ways of asking agreed, which doesn't show how current the answers were. After forced promotions, [it was late](../../spikes/results/geo-replication-run.md#what-a-reader-sees-of-a-promotion) |
| The hub's answer about its oldest event is current | Spruit can take events that the hub has removed for numbers that it skipped, and say nothing. Where an earlier answer shows the loss, it reports that (decisions [0161](../decisions/0161-a-second-question-to-the-hub-at-a-start-at-a-number.md) and [0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md)) | [Renewal run, "How far back does a partition go?"](../../spikes/results/renewal-run.md#how-far-back-does-a-partition-go): in 167 of 168 comparisons, the hub's first event had the number of the answer just before. In the other one, the hub had answered "no event yet", and then event 0 came. No event was removed between an answer and its comparison, so the run doesn't show how soon an answer follows a removal. [Geo-replication run, "A partition that had emptied"](../../spikes/results/geo-replication-run.md#two-other-observations): a library called a partition empty while a receiver still got its first event, for up to 104 minutes after the last one. [Hub run, "When nothing is left"](../../spikes/results/hub-run.md#when-nothing-is-left): the hub then goes on naming its last event as the oldest |
| A receiver that opens at a position older than all events in the hub begins at the oldest one, if the hub holds any | Spruit needs another way to find that event ([decision 0057](../decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md)) | [Spike C](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps) |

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
