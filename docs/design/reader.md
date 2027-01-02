# The per-partition hybrid reader

> *The reader reads one partition from Capture blobs until they run out. Then, if Capture has stalled, or if the consumer needs events sooner than Capture writes them and the hub still holds its position, it reads from the live hub; otherwise it waits for the next blob. It can also start on the hub. It returns to the blobs when it falls far behind and they hold its position and a later event. It can also return when the hub no longer retains its position, or when the live link stalls while Capture keeps writing. At each switch it checks that no event was lost or repeated. If it cannot confirm this, it reports a possible gap and goes on, or the read ends with an error.*

> **Status:** design, built in part. The [roadmap](../../ROADMAP.md#where-to-start) says what exists. The exact rules
> are in [`spec/`](../../spec/README.md). Some of those for the live hub and the switches are still open and wait for
> the spikes, early experiments against real Capture files and a real hub.

The reader presents one partition ([invariant 1](invariants.md)) as one continuous stream. It
reads old events from Capture blobs and recent ones from the hub over AMQP. The point where it
moves between the two is the *seam*, and at each seam the reader checks continuity.

<div class="aside">

If the program says that a hub has no Capture ([decision 0063](../decisions/0063-a-hub-without-capture.md)), the reader has only the hub to look in.
What this page says about searching or listing blobs, and about moving between the sources, is then void.

</div>

## States

<!-- states-lane -->

1. **Seeking.** Resolve the requested start to a blob and record, or to a live position. The
   start can be the earliest or newest event, a time, a sequence number or an offset. For a live position,
   go straight to step 4.
2. **Files.** Read blobs in time order: by the date and time in their names, and within one second by the number
   that Capture puts behind the default names: `14.avro`, `14_1.avro`, `14_2.avro`
   ([ITEM-23](../../spec/stream-items.md#the-partitions-blobs)). Decode and emit their events.
3. **Seam check.**
   - *When.* When the files have run out (see [Files mode](#files-mode)), wait for the next
     blob, unless the consumer needs events sooner or Capture has stalled (see
     [Switching policy](#switching-policy)).
   - *Check.* Then open AMQP at the last delivered event, inclusive, and verify the overlap:
     the first event returned must be that same event ([invariant 4](invariants.md)). If only its
     offset differs, a gap item normally says that the match is unproven
     ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)).
   - *At a start.* Until the first
     delivery, the event that a checkpoint names takes its place, and on a start at or after an offset, the event with that offset, once the reader has found it. Any other start has no such event;
     [ITEM-19](../../spec/stream-items.md#starts-and-resumes) says what each start promises.
4. **Live.** Receive over AMQP.
5. **Back to the files.** The reader looks for the last delivered event in the blobs, the reverse seam check
   ([invariant 5](invariants.md)).
   - *When.* In one of four cases (see [Switching policy](#switching-policy)): lag behind the partition's newest event exceeds
     a threshold, the hub reports the position is no longer retained, the live link has stalled while Capture holds a later
     event, or the connection to the hub has been in trouble for 30 seconds and no receiver is open.
   - *Far behind.* If the reader is only far behind, it returns to step 2 only if the blobs hold the last delivered event and a later
     one; otherwise it stays live ([decision 0054](../decisions/0054-a-chosen-switch-needs-the-position-in-both-sources.md)).
   - *Hub away.* If the hub cannot be reached, it returns to step 2 only if the blobs hold the last delivered event and a later one
     ([decision 0110](../decisions/0110-when-a-live-reads-connection-to-the-hub-breaks.md)).
   - *Place lost.* In the other two cases it has lost its place, and
     [decision 0057](../decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) says where it goes on: in the blobs, at step 2, or live.
   - *Capture stall.* After Capture has stalled,
     the files can still trail the last delivered event. While they do, and the hub holds the
     position, the reader stays live, and that is no failed check.

<div class="callout callout-gap">

If the reader cannot establish continuity where it continues reading, it reports the break once with a *gap item*,
or the read ends with an error ([invariant 7](invariants.md)). [ITEM-18](../../spec/stream-items.md#gap-items)
has the exact rules, and what is still open.

A live reader that has lost its place looks in both sources. If the files hold the last event it delivered,
it normally continues there, even if it must wait for the next file. But if the hub's next event has a lower
number than the files' one, it normally stays live ([decision 0194](../decisions/0194-the-hubs-next-event-can-come-before-the-one-in-the-files.md)). If the files don't hold that last event, and the link
has stalled, it stays live if a new receiver returns the last event and a later one in time. If neither source holds its place, it continues with the
earliest later event it finds. If the hub is too slow, this can skip events that the hub still holds. If neither
source has its place or a later event, it reports the break once and waits live ([decision 0057](../decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md)).

</div>

<div class="callout callout-first">

**One case comes before all these rules:** a source holds another event under the number that the reader looks for. The two
sources then tell different histories.

The reader reports a gap once, and delivers nothing from that source until it finds its place
there. If it cannot go on in the other one, the read ends with an error
([decision 0062](../decisions/0062-another-event-under-the-same-number.md)).

The rules below under [Switching policy](#switching-policy) are for all other cases. Files that disagree are
no sign of a stalled link either, and a new receiver that returns the last delivered event is then enough.

</div>

## The rules and the driver

This holds for the reader's code in both languages:

- **The reader's rules do no I/O,** and depend on no async runtime, no thread and no clock of their own. They are to be told what
  arrived and what time it is, and to answer with what to do next.
- **A driver is to do the reading and the waiting.** In Rust, it runs on tokio
  ([decision 0011](../decisions/0011-rust-runtime-and-credentials.md)).
- **Most rules can therefore be [tested as lists of cases](testing-programs.md#how-spruit-tests-itself-with-it),** with nothing to
  wait for. Each case can give the rules what arrived and what time it is, and check what they say to do next.
- **This leaves room for another driver,** but promises none.

### What the .NET AMQP libraries did in one run

One [run](../../spikes/results/memory-credit-takeover-run.md) on a Standard namespace showed what the two libraries reported when deliveries stopped or the connection went silent. These are observations, not promises of the libraries.

- **With `Microsoft.Azure.Amqp`, `Dispose` alone [brought 5,000 of 6,000 events](../../spikes/results/memory-credit-takeover-run.md#more-than-5000-events-on-one-link).** Then none came for a minute, and neither the link nor the connection gave notice of an ending. This fits the session's window of 5,000 transfers.
  In a separate run with `DisposeDelivery` and `Dispose` for each message, all 6,000 came. The results page therefore advises a reader on this library to call `DisposeDelivery` for every message.
- **When the connection [went silent](../../spikes/results/memory-credit-takeover-run.md#takeover),** a relay stopped traffic in both directions for five minutes. With `Microsoft.Azure.Amqp`, the receiver's link ended after 120 seconds with `amqp:connection:forced`. AMQP Lite gave no notice of an ending within five minutes.

## Attaching

- The program gives the container's address and, if it is not the default, the name format, as plain data
  ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)), or says that the hub has no Capture
  ([decision 0063](../decisions/0063-a-hub-without-capture.md)). The format is customisable,
  so never hard-code the default path. Whether Spruit can also read these from Azure Resource Manager,
  and where it learns of Capture's window settings, is open.
- Report how far back history goes: the first event of the earliest blob that holds events,
  and the hub's own earliest retained sequence number. For a start at sequence number N, and for a resume from an event numbered N, the reader need not report the files' earliest event if a later blob begins with
  an event numbered N or lower ([decision 0070](../decisions/0070-a-file-that-cannot-be-read-ends-the-read.md), [ITEM-19](../../spec/stream-items.md#starts-and-resumes)). If a read begins although a file cannot be read, and that file can hold the files' earliest event, the reader reports it as not known. Subject to these exceptions, a files-only read reports the first alone if
  it does not learn the second, and a read of a hub without Capture reports the second alone.

## Seeking

These rules rest on two assumptions about Capture: how a blob's name relates to the enqueued
times of its events, and that consecutive blobs of one history of the partition do not overlap. [Spike A](../../spikes/results/spike-a.md#blob-names-and-windows)
looked at both. A blob's name is the start of its window, and events enqueued a
little after the next blob's name were found in the earlier blob
([Platform facts](platform-facts.md#observed-in-the-spikes)). In the pairs of consecutive blobs with events that it compared, no
sequence numbers overlapped. That is what we saw, and no promise of Azure's.

- **By time.** With the default name format, and any format whose time fields run from year
  down to second, blob names sort in time order, but for several blobs of one second (ITEM-23), so the reader can list blobs by name prefix
  and skip events until the first one enqueued at the target time or later. From there on it yields every event. Which earlier blobs the listing must take
  in, and which blob to start reading from, are open: a blob named before the target can hold
  events at or after it, so the answer needs either a bound on how far a window runs past the
  next blob's name, or a rule that is safe without one. That is still open. Until it is settled, the internal readers of both libraries begin with the first file, which is safe and can be slow. A name format that does not sort by time cannot use a prefix listing; how the
  reader seeks then is an open question for the spikes.
- **By sequence number.** Blob names do not carry sequence ranges. The reader wants the last blob, in the order of ITEM-23, whose first sequence number isn't greater, leaving out blobs with no records. It looks from the last blob backwards.
  After a start, a read normally comes to the blobs that it has passed anyway. A binary search can find the wrong blob, because the first numbers don't rise throughout if the files hold two histories of the partition, as when a hub was deleted and made again under the same name. For each blob the
  search examines, read only as far as its first record, with ranged GETs. That is usually in the
  first Avro block, but a block with no records does not show that the blob has none.
  At a start at a sequence number, if the reader finds on its way back a blob of the new history whose first event has that number or a lower one, it goes no further back. Then it gives no warning of the old history. If it cannot learn that first number on its way back, for example because a request fails or the blob is in the archive tier, the search can reach the old history instead ([decision 0134](../decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md)). A resume looks at the enqueued times too if it doesn't find its event by the numbers
  ([decision 0097](../decisions/0097-capture-files-can-hold-two-histories.md), [ITEM-19](../../spec/stream-items.md#starts-and-resumes)).
- **By offset.** Offsets are compared for equality only, and the index holds none. The reader asks the hub first, unless it reads files only, then
  reads the blobs in order until it finds the event ([decision 0055](../decisions/0055-where-a-read-can-start.md)).
- **Index.** Cache one entry per blob: name, first sequence number, first enqueued time, size
  and ETag. A blob with no records has no first sequence number or time, and its entry says so.
  Avro has no footer, so the index does not hold a blob's last sequence number. Within one history of the partition, it is lower than
  the first sequence number of the next blob that holds events. The index may be persisted in a
  sidecar file. See [Files mode](#files-mode) for when blobs with no records appear.

## Files mode

- After the last listed blob, list again before deciding the files have run out. The new list takes in once more the second of
  the last blob that gave an event: `14_10.avro` comes after `14_9.avro`, although its name sorts before that one's. If that last blob itself is there in another version, the reader does not read it again, and warns
  ([decision 0083](../decisions/0083-a-capture-file-that-changes.md)). A read with an end does not list again: it lists once ([decision 0064](../decisions/0064-a-read-can-end-when-it-has-caught-up.md)). New blobs
  appear as Capture writes each window. When Capture skips empty windows (its
  `skipEmptyArchives` setting), a window with no events adds no blob.
- When Capture is set to write empty files, an empty window produces a file with a header and
  no records. Skip it. When `skipEmptyArchives` is on, a window without a blob can mean that it had no events, or that the blob
  is missing. The reader does not know the setting. So with either setting it goes by the numbers, and not by the windows ([invariant 6](invariants.md)): if the
  next blob with events begins with a higher number than the last one plus one, events are possibly missing, and it yields a gap item ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)).
- A blob that the reader needs and cannot read ends the read with an error, and gives no gap item for the failure itself
  ([decision 0070](../decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)). That includes a blob in Azure Storage's archive access tier, which cannot be read
  without rehydration. Two starts can do without such a blob, or without one that is damaged: a resume, if something else shows that no event is missing, or if the program has chosen to go past it
  ([decision 0076](../decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)), and a files-only start at the newest event, with a gap item ([decision 0075](../decisions/0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md)).
  A storage rule should not move blobs there that a program still has to read ([Known limitations](known-limitations.md#old-capture-files-in-the-archive-tier)).

## Switching policy

If the program names a Capture location, it also chooses which source a read uses ([decision 0053](../decisions/0053-which-source-a-read-uses.md)):

- **Files first,** the default: the files as far as they go, and then the rules below.
- **Live first,** with or without a limit in time: the reader tries to go live as soon as it is
  within the limit, or the files have run out. If only the hub holds the event or the checkpoint to start at, it begins live whatever the limit. It returns to the files when a forced
  switch takes it there, or when it is too far beyond the limit.
- **Files only:** the reader never opens a receiver. Such a read can be given an end: it then lists the files once and ends after them. Without an end, it waits for the next file. If it counts Capture as stalled, because for the silence time of the files it knows of a later event in the hub and no file has brought one that the read can use, it
  yields a gap item and goes on waiting. How it asks the hub is in [decision 0077](../decisions/0077-how-the-reader-asks-the-hub.md): over HTTPS for now, and later over AMQP as well, each as the fallback for the other.

If the program says that the hub has no Capture, live first is the only choice and the default. The other two are refused, and a limit has no effect.
Of the rules below, only those on the consumer group, on a broken connection and on a silent link without files then hold.

The rules on lag below are those of files first. The ones on a switch by choice, a stall of Capture, a
stalled live link, mode changes and the consumer group hold for live first too.

- Switch from files to live only when the files have run out and the consumer needs events
  sooner than Capture will write them, or when Capture has stalled. The consumer sets how far behind the hub it accepts
  being, as a time: lag that makes the reader switch, in either direction, is never a
  distance in sequence numbers ([decision 0028](../decisions/0028-what-sequence-numbers-may-be-used-for.md)).
  If waiting for the next blob would keep the lag within that time, lag alone does not make the
  reader open a receiver. A stall of Capture does, whatever lag the consumer accepts
  ([decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md), point 15).
- While Capture keeps writing, a consumer that accepts a lag of about one Capture window needs no
  event receiver, if the files hold every event from its start on and the start is not an offset. That window
  is up to its time limit (60 to 900 seconds, set per hub), or less when its size limit closes
  it first, plus the time to list and read the new blob. That figure holds while Capture and
  storage are healthy: a Capture delay or a storage outage lengthens the lag, so the setting is
  a target, not a bound. Such a consumer, and every files-only one, opens no event receiver, unless the silence time of the files is so short that healthy Capture looks
  stalled; a files-only one never does.
  The hub's limits are a fixed number of consumer groups per hub, one exclusive reader or five
  non-exclusive ones per partition in each consumer group, and an egress allowance shared by all
  readers ([Platform facts](platform-facts.md)). Blob reads count against none of these, so
  any number of such consumers, such as analysis jobs, backfills and replays, can read a partition,
  bounded only by the storage account's own limits. The reader can still learn the partition's
  newest sequence number from the hub's management requests, to tell a quiet partition from a
  stalled Capture. In the [renewal run](../../spikes/results/renewal-run.md#does-asking-take-a-receivers-place) and the [hub run](../../spikes/results/hub-run.md#a-partitions-range-over-amqp), such requests took no receiver slot. If one is
  refused, the reader goes on with the blobs, and may not notice a stall.
- Return to the files only when lag behind the partition's newest event exceeds a few Capture
  windows, when the reader has lost its place in the hub (see [States](#states)), or when the live
  link has stalled or its connection has broken (next two points). The lag threshold stops the reader switching back and forth
  between sources when it is only slightly behind.
- **By choice, the reader leaves a source only for one in which it can go on**
  ([decision 0054](../decisions/0054-a-chosen-switch-needs-the-position-in-both-sources.md)). Being far behind is such a choice, and
  so is wanting events sooner than Capture writes them. The reader pauses, for up to the answer time ([decision 0067](../decisions/0067-the-readers-set-times.md)), and
  makes the seam check before it leaves. To go back to the blobs, it must find a later event there
  too. If the check does not pass, it normally stays where it is, with no mode change. A gap item comes only if it has just found another event under the same number. It
  remembers the earliest later event that such a check found. It checks again when all the
  conditions in decision 0054, point 5, hold, and goes on delivering until then. After it has gone back
  to the blobs, it first delivers an event from them. If it would pass
  the remembered event by, it reports a gap, unless one already covers the break.
- **A broken connection** ([decision 0110](../decisions/0110-when-a-live-reads-connection-to-the-hub-breaks.md)). The reader opens the hub again at the last event that it delivered, for five minutes by default. If no receiver is open after 30 seconds, and the files hold this event and a later one, it goes on there until it can go back. On a hub without Capture, it only tries the hub. [ITEM-25](../../spec/stream-items.md#the-connection-to-the-hub) has the rules.
- **A stalled live link.** If the read cannot use files, or they show no later event, the reader asks the hub for its newest event after the silence time. If the reader has no reference yet, ITEM-18 says how a fresh start goes on. Otherwise, if the hub's newest event isn't the last one that the reader has got, it opens a new receiver at its place ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)). The rest of this point is for a program that names a Capture location. AMQP receivers have been seen to get no events for 10 to 15 minutes
  while the partition went on receiving them
  ([Platform facts](platform-facts.md#observed-behaviour-not-in-the-documentation)). A quiet
  receiver alone cannot tell this from a partition with no new events. So when the live link
  has delivered nothing for its silence time, the reader lists the files. The reference is the last event delivered, or the one
  that a resume or a start after an offset names. On a resume *at* an event, that event itself counts as later until it has been delivered ([ITEM-19](../../spec/stream-items.md#starts-and-resumes)). If Capture holds a later event, the link has stalled, and the reader makes the check of
  [invariant 5](invariants.md). If a blob holds the reference, the reader closes the
  receiver, switches to the files and reads on from the blobs. Otherwise it opens a new receiver at the
  reference. On a resume, it is enough if this returns the checkpoint's event within the answer time. If the reader has already delivered the
  reference, the new receiver must return both the reference and a later event within that time ([ITEM-18](../../spec/stream-items.md#gap-items)). Then the reader stays live, with no gap. If not, there is a gap
  ([decision 0057](../decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md)). From the files, the reader goes live
  again under the rule above, with the usual overlap check ([invariant 4](invariants.md)). If only an event's offset differs there, or at the switch to the files, the read goes on behind a gap item ("A probable match" in [ITEM-18](../../spec/stream-items.md#gap-items)). If Capture holds nothing newer, the reader asks the hub, as above. If the hub
  names the last event that the reader has got, or gives no useful answer, the reader keeps the receiver, and the silence time begins anew. Then it can only wait, and the group's
  [stall policy](groups-and-merge.md#stall-policy) decides what the merged stream does.
- Emit a mode-change item on every switch, telling the consumer that the reader has switched
  source ([invariant 9](invariants.md)). Choosing where to begin, before the first event, is not a
  switch.
- A live receiver joins the consumer group that the program named, or `$Default` if it named none and has no
  coordinator. Without a coordinator, the reader never asks for exclusive access
  ([decision 0052](../decisions/0052-the-consumer-group-of-a-live-read.md)). Reading blobs uses no consumer group. If a files-only read asks the hub over HTTPS, the request names the program's group, or `$Default`, and joins none ([decision 0077](../decisions/0077-how-the-reader-asks-the-hub.md)). Since a stall
  of Capture opens a receiver, every read that names a hub can come to need one, unless it is files-only.

## Fidelity

The reader must produce the same common view of a given event whether it reads it from Capture or
over AMQP, for the values that decisions 0019 and
[0045](../decisions/0045-the-event-model.md) cover, apart from the origin flag, the offset, which can
differ with a second region, and one named exception ([invariant 8](invariants.md)).

- Blob records give body bytes and two maps, system properties and application properties,
  whose values are long, double, string or bytes; in the files checked so far, an application
  property can also be null (see the
  [Avro record schema](platform-facts.md#avro-record-schema)). AMQP gives richer
  types and several body section kinds. Capture changes some values without an error
  ([Platform facts](platform-facts.md#observed-in-the-spikes)); how the reader keeps that
  promise is settled in
  [decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md).
- The common view holds only the fields available from both sources: sequence number, offset
  (optional, off by default), enqueued time, partition key, system properties, application
  properties, body bytes. [The event model](../../spec/event-model.md) says where each comes from.
- The enqueued time comes from `x-opt-enqueued-time` in the system properties, which has
  milliseconds. `EnqueuedTimeUtc` is a string in Avro, with whole seconds only in the files seen so far
  ([Platform facts](platform-facts.md#observed-in-the-spikes)), and the reader never uses it
  ([EVENT-4](../../spec/event-model.md#fields)).
- The acceptance test is differential: read the same range of events from both sources and
  compare the common view. See [Testing strategy](testing-strategy.md).

## Situations the reader must handle

- Capture enabled after the hub already held events. The files never get the older ones, so the
  reader normally stays live until its position has reached the first blobs (see [Switching policy](#switching-policy)).
- Capture disabled and later re-enabled.
- Blobs deleted or tiered by a storage lifecycle policy.
- Hub retention shorter than the capture delay, so the oldest hub event is newer than the
  newest blob's last event.
- Partitions added to a Premium or Dedicated hub while the reader is running.
- Compacted hubs, where sequence numbers are sparse by design.
- A live link that stops delivering while the partition keeps receiving events (see
  [Switching policy](#switching-policy)).
- A forced geo-replication promotion, where a secondary region is forced to become primary.
  The seam check compares offset and enqueued time as well as sequence number, to catch a
  number that now names a different event. If only the offset differs, it is probably the same event: the reader goes on, and a gap item says that this is unproven
  ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)). In [one run](../../spikes/results/geo-replication-run.md#lost-events-and-reused-numbers) with three forced promotions, every one of 373,329 events that got a used number
  had another offset and another time. That is no promise. One case is still open here: a live reader that compares the hub with itself. If two events agree in all three, the check cannot tell them apart.
  Whether a promotion needs another safeguard is open ([#15](https://github.com/pcshrosbree/spruit/issues/15)).
- Another event under the same number, after a promotion, with a wrong container in the settings, or with a checkpoint from another hub ([decision 0062](../decisions/0062-another-event-under-the-same-number.md)).

The platform behaviour behind each of these is in [Platform facts](platform-facts.md).

## What the hub does at a start

Two runs on Standard namespaces, the [renewal run](../../spikes/results/renewal-run.md#when-events-are-removed) and the [hub run](../../spikes/results/hub-run.md#when-the-hub-has-removed-events), showed how the hub answers at both ends of a partition. These are observations, not promises of the service.

| The receiver asks for | What the hub did | What the reader does |
| --- | --- | --- |
| Events from a number that has been removed | It gave the oldest event left, without an error | Compares that event with the one that it asked for ([ITEM-18](../../spec/stream-items.md#gap-items)) |
| Events after a number that has been removed | In the hub run, it gave the oldest event left, without an error, while there was one | Compares the number at which it is to start with the earliest event ([ITEM-19](../../spec/stream-items.md#starts-and-resumes)). If the first event has a greater number, it asks once more, with the exception described below |
| Events after the newest number | One receiver got nothing for 60 seconds, and no error. Another with the same start got the next event when it was sent | Knows that it can wait there. At a start, it asks from the newest event itself, as described below |
| Events from a number that the hub had not given out yet | It refused the receiver | Avoids this at a start, as described below |

- **To check its place in the hub, the reader asks *from* the reference,** which is the event that it has to find again ([Terms](../../spec/stream-items.md#terms)). It compares the first event's sequence number, offset and enqueued time with the reference's. If only the offset differs, that is probably the reference too ([ITEM-18](../../spec/stream-items.md#gap-items)). If it
  asked only for later events, nothing would show whether the reference was still there.
- **For a start at a sequence number N, the reader asks *after* N - 1, or *from* the newest number that the hub has reported,** if that is lower. It passes over what comes before N. A start at the newest event is one at the number after it. From the newest event itself, the reader sees whether that is still the same one ([decision 0161](../decisions/0161-a-second-question-to-the-hub-at-a-start-at-a-number.md)). If it has to open the receiver again
  before it has found the first event, it uses the same number again, so that the start does not move forward. In the hub run, while events were left, a start after a removed number gave the oldest of them. A start after -1, tried with two clients, did so too. On a partition that had never held an event, a start after -1 [waited](../../spikes/results/hub-run.md#the-end-of-a-partition). No run shows what the hub does after a number that it left out between two events.
- **If the first event has a greater number than N, the reader asks for the oldest number once more.** It does not if a gap item has already covered the start, after a silence ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)). Nor does it if the files' first event from N on is also the hub's oldest ([decision 0164](../decisions/0164-a-start-at-a-number-in-the-files-and-the-hub.md)). The hub can remove events between its first answer and that event. A start at a number has no reference to compare with, so the missing events would look like
  a hole in the numbers. An answer that comes after the event shows whether the hub has removed anything from N on ([decision 0161](../decisions/0161-a-second-question-to-the-hub-at-a-start-at-a-number.md)).
- **The reader does not use the hub's flag for an empty partition** (`IsEmpty` in Microsoft's .NET client). The flag was seen set while the partition still held events that could be read. A reader that believed it could leave out the hub's
  events at a start and report nothing. In the same answer, the oldest and the newest number were right. For a partition that had never held an event, both were -1.
- **The newest number does not show that its event is still there.** In the hub run, the hub had [removed every event of a partition](../../spikes/results/hub-run.md#when-nothing-is-left), and went on naming the last one as both the oldest and the newest, with its offset and enqueued time. It refused none of the starts that were tried then, and no event came. Then a new receiver was opened with each of four clients after number 59, the last one, and all four got event 60 when it was sent. If the hub names a later event, or one that the stream still has to yield, and a new receiver at the reader's place brings nothing, the reader takes everything up to that event as removed ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)). Before the first event, a start has rules of its own there. If the hub names the last event that the reader has got, the reader waits: it need not know whether the hub still holds that one.
- **A start at exactly an event's enqueued time can leave that event out,** even if the receiver asks for events at that time or later. In the [hub run](../../spikes/results/hub-run.md#a-start-at-an-events-time), "at or after" gave the event itself only when it was the partition's newest. It left out an event with a time of its own, and all of 20 events that shared one. "After" left the event out in all three cases. In an [earlier run](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps), a receiver asked for events "at or after" the exact enqueued time of the oldest event left, and got that event first.
  A start at a time in Spruit is to include such an event ([decision 0055](../decisions/0055-where-a-read-can-start.md), point 1). The hub run's page says what a program can do. No run shows how the hub looks for a time when enqueued times go back within a partition.
