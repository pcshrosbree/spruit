# Stream items

> *A partition's stream yields four kinds of item: event batches, watermarks, mode changes and
> gap items. This page says what each carries, when the reader yields it, and in what order
> relative to the others, and what a start or a resume promises. It also defines the canonical
> form of an item stream: the language-neutral text that golden data uses, so that the .NET and
> Rust readers can be checked against the same expected output. Rules marked open name the issue
> that settles them.*

> **Status:** specified, with open points ([#17](https://github.com/pcshrosbree/spruit/issues/17)).
> Both libraries have an internal reader of a partition's Capture files, for files that are in memory
> and a read that ends with them. No program can call it yet, and there is no reader of files in
> storage or of the live hub. Golden data for a read of files only is in
> [`testdata/stream/`](../testdata/stream/README.md) and [`testdata/partition/`](../testdata/partition/README.md).
> [`testdata/names/`](../testdata/names/README.md) has cases for file names. The tests of both libraries run those, but not yet the ones for a warning.
> [`testdata/retry/`](../testdata/retry/README.md) has cases for one request to storage with its tries. The tests of each library run those that are for it.
> [`testdata/answers/`](../testdata/answers/README.md) has cases for the wait, the error code and the id that an answer of storage names, for the pages of a listing, and for the answers to a request for a part of a blob. The tests of both libraries, .NET and Rust, run those. Only .NET's run the last kind so far, since Rust has no request for a part yet.
> [`testdata/live/`](../testdata/live/README.md) has cases for a read from the hub, also after the files have run out. The tests of both libraries read each message of these cases. No library runs the whole streams yet, since neither has a live reader.
> [`testdata/hub-answers/`](../testdata/hub-answers/README.md) has cases for the hub's answer over HTTPS to the question how far a partition goes. The tests of both libraries run them.
> More golden data is to come ([#19](https://github.com/pcshrosbree/spruit/issues/19)).

This page covers the stream of one Event Hubs partition source
([invariant 1](../docs/design/invariants.md)). Positions here are Event Hubs sequence numbers.
The core treats a position as opaque
([decision 0013](../docs/decisions/0013-mixed-broker-groups-through-connectors.md)), so the
fields that carry one are the Event Hubs connector's form of them. The items of a group's merged
stream, which carries the events of several partitions, are in [the merge rules](merge.md). The
fields of an event are in [the event model](event-model.md),
which follows [decision 0019](../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md);
this page uses only the fields it needs to place items in order.

## Terms

- **Item:** one value that the stream yields. The four kinds are those of
  [invariant 9](../docs/design/invariants.md).
- **Origin:** where an event was read from, *files* or *live*. The files are the partition's Capture
  blobs (ITEM-23); live is the hub, over AMQP. Decision 0019 and other older records call the files *archive* ([decision 0078](../docs/decisions/0078-files-in-place-of-archive.md)). Names that say
  which source fed a stream are role words outside the Event Hubs connector
  ([decision 0023](../docs/decisions/0023-naming-rules-for-the-public-interface.md)), and the
  core's items follow that rule.
- **Run:** one reading of a partition, from a start or a resume until the stream ends.
- **Reference:** the event the reader's continuity checks are anchored to. It is the last event
  the stream has yielded in this run or, until a resumed run yields its first event, the
  event that the checkpoint names, if any, with its sequence number, offset and enqueued time
  ([decision 0017](../docs/decisions/0017-checkpoints-per-partition-committed-per-group.md)). For a start at or after an offset, it is the event
  with that offset, once the reader has found it and until the first event is yielded (ITEM-19). At the offset, that event itself is still to be yielded. For a files-only start at the newest event, until the first event is yielded, it is the last event that the
  files held at the start, if the reader can tell which that is, and its sequence number, offset and enqueued time can be used. Any other
  run that has yielded nothing has no reference. The reader keeps the reference's
  sequence number, offset and enqueued time whatever the options (decision 0019, point 3); the
  [position](../docs/design/invariants.md) of invariant 2 is its sequence number.
- **Merge time:** the greatest enqueued time among the event and the events before it that the
  stream has admitted in this run, starting on a resume from the checkpoint's merge time, or as
  [decision 0026](../docs/decisions/0026-merge-time-is-a-running-maximum.md), point 4, says for a
  checkpoint without one (points 1, 3 and 4). A checkpoint from before the first event gives none (ITEM-19). An event the reader only examined, such as one read while seeking or an overlap candidate
  it discarded, does not count. The merge time never goes backwards within a run, and it is the
  event's own enqueued time unless an earlier admitted event was enqueued later. A run resumed
  after the second of three events enqueued at 7, 5 and 6 gives the third the merge time 7, as an
  unbroken run does.

## The four kinds

| Kind | Carries | Yielded |
| --- | --- | --- |
| Event batch | One or more events, in order | When events are ready and the consumer asks for the next item |
| Watermark | A time W | Not yet: see ITEM-8 |
| Mode change | The origin before and after, the reason, the reference | When the check at a switch has an outcome |
| Gap item | The bounds of a possible break, and the reason | When the reader's checks cannot establish continuity where the stream goes on (ITEM-15 to ITEM-19, and ITEM-22 before an error) |

Watermarks, mode changes and gap items are never inside a batch. They may come between two
batches or after the last one, and two of them may follow each other. A gap item may also come
before the first batch; a mode change never does (ITEM-9, ITEM-13).

### Event batches

- **ITEM-1. Events are in sequence-number order.** Within one run, each event's sequence number
  is greater than that of every event before it, and no event is yielded twice
  ([invariants 3 and 14](../docs/design/invariants.md)). Consecutive sequence numbers need not
  differ by one. Such a hole alone gives no item, except between two blobs (ITEM-18, "From blob to blob").
- **ITEM-2. A batch is never empty.**
- **ITEM-3. Batch boundaries are not part of the specified output.** Where one batch
  ends and the next begins depends on buffer sizes and timing, which each implementation tunes
  for itself, and on the live link's credit. The canonical form writes one line per event, so
  it compares the events and the other items, not the batches.
- **ITEM-4. Events of both origins never share a batch** in a partition's stream, because a
  mode change falls between them (ITEM-9). A merged batch can hold both (decision 0019,
  point 4). ITEM-2 and ITEM-4 are not visible in the canonical form; each implementation's
  tests check them on its own stream.

### Watermarks

- **ITEM-5. A watermark is a promise.** A watermark at time W promises that the stream will
  yield no further event whose merge time is before W
  ([invariant 10](../docs/design/invariants.md)). It is only ever a proven lower
  bound, never a guess from a timer or an allowance for lateness. Giving up on an idle partition
  belongs to its group's *carry on* stall policy, which reports it with a gap item.
- **ITEM-6. Watermarks never go backwards** within a run.
- **ITEM-7. The last event yielded implies a watermark.** Merge times within a partition never
  go backwards (decision 0026), so once an event with merge time T is yielded, no later event
  has a merge time before T. A consumer may treat that merge time as the partition's watermark.
- **ITEM-8 (open). Watermarks beyond the last event.** A watermark later than the last event's
  merge time lets the merge release eligible events of other partitions while this one is
  idle. Which signals prove such a bound is open
  ([#31](https://github.com/pcshrosbree/spruit/issues/31),
  [Groups and merge](../docs/design/groups-and-merge.md#merge)). A quiet receiver is never such
  a signal: the stalled live link of
  [the switching policy](../docs/design/reader.md#switching-policy) is a receiver that saw
  nothing while the partition received events. Until ITEM-8 is settled, a partition
  stream yields no watermark item; one would say nothing that ITEM-7 does not.

### Mode changes

- **ITEM-9. A mode change marks every switch** of origin after the stream's first event
  ([invariant 9](../docs/design/invariants.md)). It falls after the last event the stream yields
  from the old origin and before the first event from the new one. It is informational: a
  consumer may ignore it.
- **ITEM-10. When it is yielded.** The reader yields a mode change when the check at
  the switch has an outcome. The check passed: the origin returned or holds the reference, with
  or without a later event (ITEM-18). Or it failed: a gap item follows, unless ITEM-14 omits it. A hub
  shown to hold neither the reference nor any later event counts as a failed check (decision 0019, point 15, for
  a stall of Capture). If none of the files holds an event, or the newest event across all the files is earlier than the
  reference, the files only trail, which is no failed check (ITEM-18). A receiver that has returned nothing is still pending, unless the
  hub has been shown to hold neither the reference nor any later event. A switch that ends before the check has an outcome, such as a receiver that cannot be opened and
  an error that ends the stream, yields no mode change. Nor does a switch by choice whose check does not pass: it
  does not take place (ITEM-18). Two mode changes may
  follow each other with no event between them, for example `caught-up` on a quiet partition,
  then `live-stalled`.
- **ITEM-11. Fields.**
  - *from* and *to:* the origins, `files` or `live`.
  - *reason:* one of the reasons below.
  - *reference:* the sequence number of the reference at the switch.
- **ITEM-12. Reasons.** Each names what triggered the switch, from a rule in
  [the reader design](../docs/design/reader.md) or decision 0019. The
  settings on lag are [#28](https://github.com/pcshrosbree/spruit/issues/28)'s. The four *set times* of the reader, which this page calls the answer time, the silence time of the live link, the silence time of the
  files, and the check interval, are settings of a hub ([decision 0067](../docs/decisions/0067-the-readers-set-times.md)). Points 2, 5 and 6 there say how they are measured: on a clock that only runs forward,
  and a silence only while the source could deliver. The silence time of the live link does not count while the reader looks for its place (ITEM-18). Their default values are open.

  | Reason | From | To | Trigger |
  | --- | --- | --- | --- |
  | `caught-up` | files | live | The files have run out and the consumer accepts less lag than waiting for the next blob would give ([Switching policy](../docs/design/reader.md#switching-policy)) |
  | `live-available` | files | live | The consumer reads live first, and one of these holds: it set no limit, the reader is within the limit, or the files have run out ([decision 0053](../docs/decisions/0053-which-source-a-read-uses.md), points 3 and 8) |
  | `files-stalled` | files | live | The files have run out: they hold no event after the reference. And for the silence time of the files, the hub has held a later event than the files and no blob has brought one; if none of the files holds an event, that counts too. This applies whatever lag the consumer accepts, but never to a files-only read. This is decision 0019, point 15, and its detection is [#40](https://github.com/pcshrosbree/spruit/issues/40)'s |
  | `fell-behind` | live | files | Lag behind the partition's newest event exceeds the return threshold. For a read that is live first, that is the limit and a margin (#28); without a limit it has none |
  | `live-position-expired` | live | files | The hub no longer holds the reference, no gap item has reported that yet, and the reader goes on in the files (ITEM-18, "A lost place") |
  | `live-stalled` | live | files | The live link delivered nothing for its silence time, the files hold a later event, and the reader goes on in the files (ITEM-18, "A lost place") |
  | `live-unavailable` | live | files | There has been trouble with the hub for 30 seconds, no receiver is open, and the files hold the reference and a later event (ITEM-25) |

  `caught-up`, `live-available` and `fell-behind` are switches *by choice*: the reader could go on in the origin that it
  is using. The other four are *forced*. A switch by choice takes place only after the check in the other
  origin has passed (ITEM-18).

  After `files-stalled`, the reader returns to the files only when a blob holds the
  reference (decision 0019, point 15, "Back to the archive"), unless it has lost its place since (ITEM-18, "A lost place"). Which reason a mode change carries
  when several triggers hold at once is open (#28, #40).

- **ITEM-13. Choosing where to begin is not a switch.** Until the stream has yielded
  its first event, the reader may begin in either origin and may move from one to the other, for
  example a new reader that finds no event in any of the files and then reads live for lag. None of that
  yields a mode change. The first event's origin says where the stream began (decision 0019,
  point 4).
- **ITEM-14. A mode change comes before the gap item of the same switch.** When the
  check at a forced switch fails, the stream yields the mode change, then the gap item, then the first
  event from the new origin, if there is one. If a gap item with no *next found* already covers this break and
  the stream has yielded no event since, omit the gap item alone. Yield the mode change, then the first event from
  the new origin, if there is one, before considering another switch. The earlier gap item stands.
  If the stream ends because of a mismatch (ITEM-18), there is no mode change: the reader goes on in no origin.

### Gap items

- **ITEM-15. A gap item marks a possible break.** The reader yields one when its checks cannot establish continuity where the stream
  goes on ([invariant 7](../docs/design/invariants.md)): an event that it should have yielded may be missing. A gap item does not say that events were lost,
  only that the reader cannot prove they were not. One break gives one gap item. The reason `event-unreadable` is another matter: the event is there, and the reader cannot read it (ITEM-18, "An unreadable event"). If a needed blob cannot be read, ITEM-22 says which gap items come before the error, and ITEM-19 when one takes the error's place.
- **ITEM-16. Fields.**
  - *last known:* the reference when the break was found, or `null` if there is none, or if the stream has not yielded it and still has to (a resume *at* an event, ITEM-19), or for `file-unreadable` if the hub has named a lower sequence number than the checkpoint's (ITEM-19).
  - *next found:* the first event later than the break that the reader has found in the origin it
    reads after the check, whether or not the stream goes on to yield it; or `null` if it had
    found none there when the check was made, because the origin held none or none it could
    read. For `event-unreadable` it is always `null`, also if a later event is there. It is also `null`, for each reason of ITEM-18, if that event's sequence number or enqueued time cannot be used (ITEM-22).
  - *reason:* one of the reasons below.
  - *requested:* for `start-unavailable`, the sequence number N of ITEM-19;
    otherwise `null`.
  - *unreadable event:* only with the reason `event-unreadable`: the sequence number and the enqueued time of the event that the item stands for.

  Each bound gives a sequence number and an enqueued time. In the ordinary case the bounds are
  exclusive: an event that may be missing has a sequence number greater than that of *last known*
  and less than that of *next found*. A `null` *last known* means that nothing earlier is known; a
  `null` *next found* means that nothing later was found, that the reader could not tell which event comes next ("A mismatch" in ITEM-18), or that this event's number or time cannot be used. For `event-unreadable` it says nothing about later events, and the event that is missing is the one that the item names. For `position-mismatch` the bounds limit nothing: an
  event that may be missing can have any sequence number, and a `null` *next found* means only that no event is ready to be yielded, or that the stream ends. For `position-unproven` they limit nothing either, and a `null` *next found* means the same. The enqueued times let a consumer of a merged stream place the
  gap in time. Decisions
  [0032](../docs/decisions/0032-how-a-merged-stream-ends.md) and
  [0033](../docs/decisions/0033-a-group-that-carries-on.md) use older names: *after* in both is
  *last known*, and *before* in 0033 is *next found*.
- **ITEM-17. Placement.** If the stream carries on after the break, the gap item falls
  immediately before the event that is its *next found*, with the one for a probable match first if there are two (ITEM-18). If the reader cannot read that event, the event's own gap item comes in its place ("An unreadable event" there). If the failure ends the stream, the gap item
  is the last item before the error, or the gap items are the last ones if ITEM-18 asks for two, unless it was yielded earlier for a disagreement that ends the stream only now (ITEM-18). When *next found* is `null` and the stream carries on, the
  reader yields the gap item as soon as the check is made and does not wait for an event to bound
  it (decision 0019, point 15); the event that later arrives gets no second gap item for the same break. A blob
  that the reader needs and cannot read ends the stream ([decision 0070](../docs/decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)), except where ITEM-19, "A blob that cannot be read, at a start", lets it carry on. ITEM-25 says which failures of the hub do. Which
  others do is open ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
- **ITEM-18. Reasons.** Each names the check that failed. What triggered the check is
  on the mode change before it, if there is one, as decision 0019, point 15, says for
  a stall of Capture.

  | Reason | Check | Fails when |
  | --- | --- | --- |
  | `live-position-missing` | The overlap of [invariant 4](../docs/design/invariants.md), whenever a receiver opens at the reference: at a switch to live, when a resumed run opens live before its first event, or when a live receiver reconnects | The first event the hub returns has a sequence number greater than the reference's |
  | `files-position-missing` | The confirmation of [invariant 5](../docs/design/invariants.md): at a switch to the files, or when a resumed run opens the files before its first event | The files hold an event later than the reference, and no blob holds the reference. (In a blob, a reference behind a greater sequence number does not count: ITEM-19.) On a files-only resume *after* an event, it does not fail if the first such event has the reference's sequence number plus one and is the first in its blob. In a files-only read, if the hub has confirmed the checkpoint's event as its newest and the first later event is the first in its blob, "From blob to blob" decides instead (ITEM-19) |
  | `file-unreadable` | Finding the checkpoint's event, or the end of the files for a start at the newest event | At a files-only start at the newest event, a blob that can hold the end of the files cannot be read. At a resume, a blob that can hold the checkpoint's event cannot be read, nothing else shows that no event is missing, and the program has chosen to go past it (ITEM-19, "A blob that cannot be read, at a start"). No other case has this reason |
  | `start-unavailable` | A start at sequence number N (ITEM-19) | N is earlier than the earliest event either origin holds. For a files-only read instead: the reader finds an event numbered above N, and no blob begins with N or a lower number |
  | `files-stalled` | Waiting for the next blob, in a files-only read ([decision 0053](../docs/decisions/0053-which-source-a-read-uses.md), point 11) | For the silence time of the files, the reader has remembered an event that the hub named, and no blob has brought an event that belongs to the read and is later than the reference, if there is one |
  | `position-mismatch` | Every comparison with the reference, in either origin, but not the step from one blob to the next ("From blob to blob" below) | The origin holds an event with the reference's sequence number and another enqueued time ("A mismatch" below). Or, at a files-only resume, the files show another history ("Another history" below) |
  | `position-unproven` | The same comparisons, except in the two cases that are open under "A probable match" below. In the search of ITEM-19, only its second step | The origin holds an event with the reference's sequence number and enqueued time and another offset, and the reader goes on by it ("A probable match" below) |
  | `known-event-missing` | A check that did not pass, at a switch by choice, at a resume or at a start with live first, or a check after the reader had lost its place, or a search for an offset in the hub (ITEM-19), had found a later event (below). Or, in a files-only read, the hub had named an event that belongs to the read and is later than the reference, if there is one. The reader remembers it in the same way. It asks the hub one question at a time, and none while it remembers an event | The stream is about to yield an event later than that one, and has not yielded that one |
  | `files-continuity-unproven` | The step from one blob to the next ("From blob to blob" below) | The next blob that holds events begins with a sequence number greater than the last one plus one |
  | `event-unreadable` | Reading the next live message ("An unreadable event" below) | The message cannot be read, and its sequence number, enqueued time and offset can be used ([EVENT-20](event-model.md#what-cannot-be-kept)) |

  A check passes when it finds the reference in the origin (invariants 4 and 5). In an *exact match*, the sequence number,
  offset and enqueued time are all the same. The reader then yields nothing for
  it and carries on from the next event. If only the offset differs, it is a *probable match* (below). Only an event that has not been yielded yet is yielded, once: the first event of a fresh start, and the event of a resume *at* an event (ITEM-19).

  **An unreadable event** ([decision 0113](../docs/decisions/0113-a-live-message-that-is-wrong-inside.md)). The hub holds an event whose message the reader cannot read (EVENT-20, or EVENT-22 for one with too many entries).
  - *Its gap item* comes where the event would have come, and only then. A message that the reader meets only in a check brings none, and neither does the event after which a resume begins.
  - *Its fields:* the *last known* is the last event that the program has had: the last one that the stream has yielded or, before that, the event after which a resumed run goes on. It is `null` if there is none, as at a start, or if the checkpoint names an event that the program has not had. There is no *next found*: the reader yields the item at once, and does not wait for a later event. The *unreadable event* says which one it stands for.
  - *It stands for this event alone.* Several such events in a row give one item each. No other gap item covers it, and it covers no other break: what this rule and ITEM-14 say of a gap item with no *next found* does not hold for it. Other gap items for the same place come first, and can have this event as their *next found*. If the reader remembered this event from a check, it forgets it with the item. If it passes a remembered event with a lower number, `known-event-missing` comes first, as before every later event.
  - *The reference stays.* The event is not yielded, so the reference is the same as before, and the event does not count for the merge time. The item changes no checkpoint. If the stream has not yielded any event, it still has not.
  - *What the program can do* is as for every gap item: stop there or go on ([the API design](../docs/design/api.md#what-a-gap-says)). A program that stops meets the item again after a restart, if the reader comes to the event again.
  - *Once in a stream.* The reader keeps the sequence number and the enqueued time of the last unreadable event that it has reported. It reports none that has neither a higher number nor a later time, also after it has opened the hub again. If the hub's clock went back, an item can come twice.
  - *In every comparison* by sequence number, offset and enqueued time, the event counts like any other. It can be the reference that a check finds, the event with which a start or a resume begins, and the later event for which the reader waits. The comparison of the rest (EVENT-16) is left out.
  - *In the files,* the same event can be sound. If the reader goes on there with the reference, it yields the event as usual, also after the gap item.

  **A probable match** ([decision 0098](../docs/decisions/0098-when-only-the-offset-differs.md)). An event with the reference's sequence number and enqueued time and another offset is probably the reference. The reader compares the times in whole milliseconds and the offsets as text, and reads nothing out of an offset. If a field cannot be used, there is no such match.
  - *Where a rule asks for the reference,* a probable match counts as an exact one, if this page does not say otherwise. All other conditions of that rule stay. After it, the reader does what it does after an exact match: it goes on behind the event or, on a resume *at* an event, yields it once.
  - *The gap item.* When the reader goes on by a probable match, the stream yields a gap item with the reason `position-unproven`. Nothing is known to be missing. The item says only that the reader cannot prove that the two events are the same. There is one for each match by which the reader goes on. A check that leads to nothing, such as one for a switch that does not take place, brings none.
  - *Its place* is after the mode change, if there is one, and before any other gap item for the same place. If the reader has no event in hand to yield, the item comes at once. It covers no other break, and no other gap item covers it.
  - *In a files-only read,* the reader has an event in hand if the blobs of its listing hold one that it can yield, with no fault before it that ends the stream.
  - *When it applies:* to two events from different origins, or if the reader cannot tell where the reference came from. A checkpoint does not say from which origin its event came. So all this holds at every resume from an event, in a files-only read too.
  - *Without a reference,* nothing is joined. If both origins offer an event with the same sequence number and enqueued time, as the first one of a fresh start that has no reference or as the next one after a lost place, it is one event, whatever its offsets are, and is yielded once. It brings no `position-unproven`, also if the reader looks in the hub first. A gap item for the lost place comes as before.
  - *A start at or after an offset* has a reference, once the reader has found the event with exactly that offset (ITEM-19). So if the reader goes on by a probable match with it in the other origin, the gap item comes. At the offset, the event is yielded once, behind the item, and *last known* is `null`. After it, the event is *last known*, and is not yielded.
  - *Open:* two cases on a partition whose history may have changed. One is a live reader that compares the hub with itself, as when a receiver reconnects. The other is everything from a forced switch to the files, after a broken or silent link, until the hub gives events again.

  **From blob to blob** ([decision 0071](../docs/decisions/0071-a-step-between-two-files-is-a-possible-gap.md)). When the stream goes from one blob to the next one that holds events, the reader compares the last sequence number in the earlier blob with the first in the later one. Blobs without events
  are passed over. If the step is exactly one, no event is missing between them, within one history of the partition ("Another history" below). If it is larger, events are possibly missing, or the hub skipped a number, and the stream yields a gap item with the reason `files-continuity-unproven`. The step itself does not end the stream. If the later number is not greater,
  the stream ends with the error `sequence-number-not-rising`.
  - The comparison looks at the two numbers alone. Under the same number, the later blob can hold another event or the same one again, as when a blob is there twice. Either is this error, and no mismatch.
  - The comparison begins with the first event from the files that is due, or with the reference once the files have confirmed it, or the hub has at a resume (ITEM-19). On a start after an offset, finding the event with that offset confirms it. What a search passes over is not compared.
  - If a gap item covers the break already, there is no second one. If the stream is about to pass a remembered event in it, the reason is `known-event-missing`. A mismatch covers no other break.
  - The size of the step counts for nothing else, and no number of events may be worked out from it.

  **A switch by choice** ([decision 0054](../docs/decisions/0054-a-chosen-switch-needs-the-position-in-both-sources.md)):
  - *The check.* The stream yields nothing from the start of the check to its outcome, so the reference
    is the last event yielded throughout. The outcomes are: *passed*, *failed*, *trails* (the files only trail, below)
    and *abandoned*, when there has been no other outcome within the answer time. A forced switch ends the check.
  - *Passed:* the other origin holds the reference and, for `fell-behind`, also an event later than it. The
    switch takes place before the stream yields another event. For `fell-behind`, if the
    files hold the reference and no later event, the outcome is *trails*, so the reader does not wait for a later event.
  - *Any other outcome:* the switch does not take place. The reader goes on where it is, and yields no mode
    change and no gap item.
  - *The remembered event.* If a check fails or is abandoned, the reader remembers, for that origin, the event
    with the lowest sequence number among the events later than the reference that the check found. Other events that it may have seen in the check do not
    count. Before the stream yields an event later than the remembered one, without having yielded that one, it yields a gap
    item with the reason `known-event-missing`, unless another gap item covers that break. The reader
    forgets the event when the stream has yielded it, or a later one.
  - *What a gap item covers:* the events between its bounds. One with no *next found* covers everything up to
    the next event that the stream yields. No other gap item is yielded for what one covers, whatever check finds it. For a mismatch, see "A mismatch" below. The one for a probable match covers nothing, and the one for an unreadable event covers that event alone. Neither of these two suspends the evidence of a stall. And no other gap item takes the place of one that is due for an unreadable event.
  - *Evidence of a stall.* A remembered event of the hub counts as a later event in the hub for
    `files-stalled` (ITEM-12), even if the hub no longer holds it. A gap item with no *next found*
    suspends that until the stream yields its next event. A remembered event that is still ahead then counts again.
  - *The next check* by choice in the same origin is due when all of this holds: the trigger holds; the reader
    remembers no event of that origin; and, if the last check there was abandoned or found no later event, the check
    interval has passed since it ended, whether or not the stream has
    yielded anything since. When the reader has gone from live to the files, by a switch or before its first event, no check is due before the stream has yielded an event from there
    (decision 0053, point 6). A check that is due is made before the stream yields another event. Until one is due, the
    stream goes on.
  - An event with the reference's sequence number and another enqueued time is not a failed check
    of this kind ("A mismatch" below).

  **A start with live first** ([decision 0053](../docs/decisions/0053-which-source-a-read-uses.md), point 7). ITEM-19 says which event the start selects. If that cannot be told without the hub's
  answer, the reader waits for the answer time (ITEM-19, "Open"). If the files hold the selected event, the reader tries the hub first when there is no limit, when the event is within it, or when this is a resume and the files hold no later event, whether or not it knows that the hub holds the event. That is a check by choice, with its time limit. On a fresh start, the selected event stands in for the reference, in the comparison and for the remembered event. If the check passes, the stream
  begins live. If it fails or is abandoned, the stream begins in the files, and the rules above for the remembered event and the next check hold. On a fresh start, the selected event is the first that the stream yields in each of these cases. An event with the same sequence number and another
  enqueued time is a mismatch (below). If only the offset differs, it is the same event, and on a fresh start that has no reference, no gap item says so ("A probable match" above). If only the hub holds the selected event, the stream begins live, whatever the limit. A resume *after* an event has that event as its reference, which is not yielded again. The event of a resume *at* an event is yielded first.

  **A resume** follows the same decision. While one origin holds the checkpoint's event, the reader begins there, and
  a failed check in the other yields no gap item. What that check found is remembered as above. A forced switch
  after that follows the rules above.

  **Another history** ([decision 0097](../docs/decisions/0097-capture-files-can-hold-two-histories.md)). A partition's sequence numbers can begin again, as when a hub was deleted and made again under the same name. The files can then hold two *histories*. A files-only resume whose search does not find the checkpoint's event can show that. ITEM-19, "The search for a checkpoint's event", says when.
  - The stream yields a gap item with the reason `position-mismatch` and no *next found*, and right after it ends with the error of that name. For the item's *last known*, ITEM-16 holds. The error gives the files as the origin, and the sequence number, offset and enqueued time of the checkpoint's event and of the event that shows the other history, and nothing of their contents.
  - A clock that went back can give the same picture in one history. The reader cannot tell the two apart.
  - *Open:* what a read that also uses the hub does when the files show another history.

  **A lost place** ([decision 0057](../docs/decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md)). A live reader has lost its place when the hub no longer holds the
  reference, when the hub refuses the place itself (ITEM-25), or when the link has stalled: it brought nothing for its silence time, and the files hold a later event. The first two causes no longer count once a
  gap item has reported them. The reader then looks in both origins, and the stream yields nothing until it knows where it goes on:
  - *The files hold the reference,* with or without a later event: it goes on there, with the mode change and no gap item but the one for a probable match. After a broken or silent link, what a probable match means here is open ("A probable match" above).
  - *The files do not hold it, and the link has stalled:* it opens a new receiver at the reference. If that returns the reference and an event that the stream can yield within the answer time, the reader stays live, and the stream yields no item for that.
  - *Neither holds it:* it goes on with the earliest event later than the reference that either origin holds, and stays live if both hold that event (open for one case, ITEM-19).
    The stream yields one gap item, unless an earlier one with no *next found* still covers the break (ITEM-14), and that event right after it. The gap item is open for one case (ITEM-19).
    Its *next found* is that event. Its reason is that of the origin in which the reader goes on, `live-position-missing` with no mode change or `files-position-missing` after the mode change.
  - *Neither holds it or a later event:* one gap item with no *next found*, unless one already covers the break, and the reader stays live. The gap item is open for one case (ITEM-19). If the hub has refused the place, this page does not say yet where the reader opens the next receiver (ITEM-25).

  Whichever origin it goes on in, the reader remembers the earliest later event that it found in the other one, as after a switch by choice whose check failed. If it still
  remembers one of that origin, it keeps the lower of the two.

  If the hub has refused the place, there is nothing to wait for (ITEM-25). Otherwise the reader waits for the hub for the answer time. It runs from the opening of the new receiver until that brings an event that the stream can yield; a reference that
  it has yielded does not end it. If the time ends and the files hold a later event, the reader goes on there as if the hub held neither the reference nor a later event. If the files only trail, the reader does not wait for them to catch up. If the files
  only trail, the end of the answer time alone establishes no loss, and what the reader does then is open ([#40](https://github.com/pcshrosbree/spruit/issues/40)).

  A fresh start that has no reference and has yielded nothing has no place to lose. If the live link brings nothing for its silence time, the reader looks in the files for the first event that
  satisfies the start as ITEM-19 has settled it. If it finds that event, the usual rules on where to begin apply, "A start with live first" above included. The silence itself calls for no overlap check, no gap item and no mode change.

  A resume follows this only if neither origin holds the checkpoint's event, and yields no mode change. Three questions are open about one that has gone on without a blob that cannot be read, and has not yielded an event yet. ITEM-19 marks them, and "open for one case" in this rule points to them. If a blob that can hold that event cannot be read, ITEM-19 says whether there is a gap item ("A blob that cannot be read, at a start"). If the files lack that event and hold a later one, the reader waits
  for the hub's answer for the answer time too: a hub that returns that event has answered. Without an answer, the reader goes on as if the hub held neither. If both origins then hold the earliest later event, the stream begins
  in the hub for a read that is live first, whatever its limit, and in the files for any other (open for one case, ITEM-19). The switch to live after `files-stalled` follows decision 0019, point 15, instead, and the answer time does not end it ([#40](https://github.com/pcshrosbree/spruit/issues/40)); a place lost after that switch follows this rule. If the files
  bring an event later than the reference before that switch has an outcome, the reader gives the switch up and goes on in the files. The switch then gives no mode change and no gap item; the step to that blob is compared as usual ("From blob to blob").

  **A mismatch** ([decision 0062](../docs/decisions/0062-another-event-under-the-same-number.md)). An origin *disagrees* from the moment when a
  check finds an event there with the reference's sequence number and another enqueued time. A mismatch needs all three fields of both events. If one of them is missing or cannot be used, this comparison finds none. Nor is there one if a sequence number before that event does not rise, or if the event stands behind a greater number in its blob, in the cases that ITEM-19 describes. It goes on disagreeing, also when the
  reference has moved on, until a check finds the current reference there, by an exact match or a probable one. Until then, its sequence numbers do not order its events among those of the stream.
  These rules come before the others:
  - *When it is found,* the other origin has to hold the reference. If it does, the stream goes on there. For a stalled link, a new receiver that returns the reference is enough. If the
    other origin does not hold it, or gives no answer within the answer time, the stream ends with an error.
  - *While it lasts,* every check that the other rules ask for is made there as usual, at a forced switch and for "A lost place" too. A check that finds the reference ends the disagreement, and the
    other rules go on from there. Until then the reader yields and remembers no event of that origin, and forgets one that it remembered. For choosing where to go on, the origin counts as
    holding no later event, and a later event in the files is no sign of a stalled link. Another mismatch found there changes nothing. The next check by choice is due as after one that found no later event.
  - *If `files-stalled` triggers,* the check of the hub is made as usual. If the hub disagrees after it, newly or still, the stream ends with an error and no mode change. The hub's newest
    sequence number counts for that trigger even while the hub disagrees.
  - *One gap item* is yielded for a disagreement, when it is found, and one alone if both origins disagree in the same check. A mode change comes before it only if the reader changes its origin. It covers no
    other break, and no other gap item covers it. If the stream ends later because of a disagreement that was reported, no second one is yielded.
  - *No reference to tell:* the reader takes the earliest event of both origins, at a fresh start or because neither origin holds the reference, and the two have the same sequence number and another enqueued
    time. Then no event is selected. The stream ends with an error, after a `position-mismatch` item with no *next found*. If `start-unavailable` applies as well, that item comes first, with no *next found* either.
  - *For a start at or after an offset,* the event with that offset takes the reference's place in these rules (ITEM-19). At the offset, *last known* is `null`, and that event is yielded first. After it, that event is *last known*, and is not yielded.
  - *The error* has a kind of its own. For each disagreement that still stands, it gives the origin, and the reference and the other event as they were when it was found. Without a reference to tell, it gives the two events and their origins. Of each event it gives the sequence number, offset and enqueued time, and nothing of the contents.

  The *next found* bound for each reason:
  - `position-mismatch`: the next event that the reader has in hand to yield, or `null` if it has none or the stream ends.
  - `position-unproven`: the next event that the reader has in hand to yield, or `null` if it has none or the stream ends. On a resume *at* an event, that is the event itself, as the origin has it, and *last known* is `null`.
  - `live-position-missing`: the first event the hub returns.
  - `files-position-missing`: the first event in the files later than the reference.
  - `file-unreadable`: on a resume, the *next event* of ITEM-19, "A blob that cannot be read, at a start",
    or `null` if there is none. Blobs that
    cannot be read before that event are one break. If the hub has named a lower sequence number than the checkpoint's,
    both bounds are `null`, since the checkpoint may belong to another history. So they are at a start at the newest event.
  - `files-stalled`: `null`. The reader yields the item when it notices the stall. The stall ends when the stream yields an event, and until then no other gap item is yielded for that break.
  - `known-event-missing`: the event that is about to be yielded.
  - `files-continuity-unproven`: the first event of the later blob, or `null` as ITEM-16 says. *last known* is the last event of the earlier one, or the checkpoint's event if the hub has confirmed it (ITEM-19) and the stream has yielded no event since.
  - `start-unavailable`: the first event at or after N that the reader has found, or `null` if it
    has found none or the origins disagree about it. *last known* is `null`.

  Silence alone establishes no outcome: a receiver that has returned nothing leaves the check
  pending. A quiet receiver is not enough to tell the three cases at the hub apart: it holds the
  reference and nothing later (the check passes once the receiver returns the reference and
  invariant 4 confirms it); it holds neither the reference nor any later event, because every
  one has expired (decision 0019, point 15); or nothing has arrived yet (still pending). In the
  second case, once the reader has established it, "A lost place" above applies to a live reader and to a resume. At the switch to live after `files-stalled`, the stream yields a gap item at once, with the reference as *last known* and
  `null` as *next found* (ITEM-17), and carries on with the next event the hub delivers, which gets no
  second gap item, unless it cannot be read ("An unreadable event" above). Which reason a gap item with no *next found* carries in this case, and how the
  reader establishes the case rather than waiting on a quiet partition, are open
  ([#40](https://github.com/pcshrosbree/spruit/issues/40),
  [#22](https://github.com/pcshrosbree/spruit/issues/22)).

  The files only trail while none of them holds an event, or the newest event across all the files has a sequence number
  below the reference's. That is no failed check of invariant 5 and no gap item (decision 0019,
  point 15, "Back to the archive"), unless a files-only resume finds another history (above). Once the files reach the reference's sequence number,
  the check above applies.

  Open:
  - **Several failed checks for one break,** where neither "A lost place" nor decision 0019, point 15, settles it: which reason and which bounds the one gap item carries ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
  - **Errors, and the order of the attempts,** when a live reader has lost its place or a resumed one looks for its place: in which order it asks the origins, how often
    it tries again, and what an error in one of them means, except where ITEM-22 and ITEM-25 say it ([#22](https://github.com/pcshrosbree/spruit/issues/22),
    [#27](https://github.com/pcshrosbree/spruit/issues/27),
    [#40](https://github.com/pcshrosbree/spruit/issues/40)).
  - **Two gap items that would share a *next found* event,** if neither is for a probable match, and the bounds when the reader carries on
    from a position other than the one it checked: ITEM-17's placement covers neither
    ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
  - which failures the reader carries on after, and from where, and which end the stream
    ([#27](https://github.com/pcshrosbree/spruit/issues/27)). Decision 0057 settles it for a lost place, decision 0070 for a blob that cannot be read, and decision 0110 for the connection to the hub.

  One more reason, `source-stalled`, appears in merged streams only: the merge yields it for a
  partition that a group has passed over. It reports that, and not a break in the partition's stream, so
  [MERGE-20](merge.md#stall-policy) gives its bounds and its place, not ITEM-15 to ITEM-17.

  A connector may attach a detail to a gap item in its own terms, such as the name of the blob
  that could not be read. The detail is not part of the canonical form.

### Starts and resumes

- **ITEM-19. What a start promises.** A start makes a continuity claim only as far as
  it names a position the reader can check:
  - **The earliest event.** For a files-only read, see below. Otherwise it is the event with the lowest sequence number
    that either origin holds (decision 0054). The start itself yields no gap item, whatever
    the files hold; failures after it still do (below). That includes a new reader that
    finds no event in any of them, and one that then reads live for lag or because Capture has
    stalled (decision 0019, point 15).
  - **The newest event.** The stream begins right after the end that the hub reports for this start, or, if it reports an empty partition,
    with the next event enqueued there ([decision 0055](../docs/decisions/0055-where-a-read-can-start.md)). The start itself yields no gap item, with one exception in a files-only read ("A blob that cannot be read, at a start", below).
  - **A time T.** The stream begins with the first event, in order of sequence number, whose enqueued time is T or later; for a files-only read, see below. T is
    rounded up to a whole millisecond. Every later event follows, even one with an enqueued time before T, since enqueued times can go
    backwards. If T is earlier than every enqueued time that either origin holds, that is the earliest event. If no origin holds an event at T or later yet,
    the reader waits for the first and passes over those before it. None of this yields a gap item by itself.
  - **A sequence number N.** The stream begins with the first event whose sequence number is N
    or greater; for a files-only read, see below. If N is earlier than the earliest event either origin holds, the stream first
    yields a gap item with the reason `start-unavailable` (ITEM-18). If N falls in a hole within
    the events the origins hold, it yields none: sequence numbers have holes
    ([invariant 3](../docs/design/invariants.md)), and the reader cannot tell such a hole from
    a lost event. The reader compares N with the earliest event once, when it looks for the start, and leaves out an origin that holds none. A flag by which the hub calls a partition empty does not show that it holds none ([What the hub does at a start](../docs/design/reader.md#what-the-hub-does-at-a-start)). If there is nothing to compare with, or neither origin
    holds an event numbered N or greater yet, the reader waits for the first and passes over those before it, with
    no gap item. A start *after* a sequence number M is a start at M + 1, so N is then M + 1. After the highest possible number, the consumer gets an error at once.
  - **An offset.** The reader looks for the event with that offset, first in the hub and then in the files as they are at that time. It compares offsets for equality
    only. In the hub it opens a receiver at the offset, inclusive, and waits for the first event for the answer time. If it finds the event, a start *at* the offset yields that as
    the first. For a start *after* the offset, the event is the reference until the first event is yielded, and takes the place of a checkpoint's event in the next point and in ITEM-18. It is not yielded, and it does not count for the merge time. If the hub returned another event, and the files hold the one asked for,
    that is a check of the hub with the event asked for as the reference: a later event is remembered, and another event under the same sequence number gives a gap item (ITEM-18). If the hub refuses the offset, the reader looks for it in the files too, and compares it exactly there. If it finds the event, that is the reference, as above ([decision 0098](../docs/decisions/0098-when-only-the-offset-differs.md)). *Open:* how the reader tells that a refusal is about the offset. One that it does not know as such is an ordinary error of the hub. If the reader has looked everywhere and has not found the event, the stream ends with an error before its first item. The error says
    whether the hub gave an answer or refused the offset, and which blobs could not be read ([decision 0112](../docs/decisions/0112-how-much-of-a-files-name-an-error-keeps.md)): it has the number of all of them, and a list with a place for each of the first 100, in the order of ITEM-23. [CAP-33](capture-file.md#errors) says what of a name stands there. If it leaves a name out, that place stays empty, and no later blob moves up. The error's text gives the number and the name of the first blob, or the number alone if CAP-33 lets no name of that blob into the error. The first request that the search needs and that fails ends the stream at once with the error of that request ([decision 0093](../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md)): if its limit is over, if the strategy refuses it or gives up, if a wait does not fit, or if it ends with one of the failures under "What is tried again" in ITEM-24, also before the first try. A failure in fetching ahead does not count. A blob that cannot be read for another reason is passed over, and yields no gap item: if the event is found in a later blob, the unreadable one lies before the start. If the stream begins in the files, the reader closes the receiver that it opened for the search.
  - **An offset with a sequence number** ([decision 0119](../docs/decisions/0119-a-start-at-an-offset-can-carry-the-number.md)). A start at or after an offset can also carry a number. Then the event that the reader looks for has both, and one with only one of the two is not that event. The rest of the point above holds, with these additions:
    - *In the hub,* only the first event that the receiver brings counts. If it has another offset or another number, the hub returned another event, and the reader looks in the files. If it has the offset, and its number cannot be used, the stream ends with the error for that number (EVENT-5).
    - *In the files,* the reader goes through the events in their order and takes the first one that has both. An event that is not the one is passed over, also if its enqueued time cannot be used.
    - *If no event has both,* the error also says whether the reader has met an event with the offset and another number, in the hub or in the files, and gives the number of the first one that it met. It gives nothing else of that event.
    - *An event with the number and another offset* is never a probable match in this search. Once the event is found, "A probable match" in ITEM-18 holds for the other origin.
    - *In a checkpoint,* the start as it was given has the number too.
  - **A checkpoint *after* an event.** A resume is a continuity claim: the checkpoint's event is the reference
    until the stream yields its first event. Each origin the reader opens before then is checked
    against it as ITEM-18 says, the files by invariant 5's confirmation and the hub by invariant
    4's overlap, opening at the reference, inclusive. Moving from one origin to the other before
    the first event yields no mode change (ITEM-13). If a check finds another event under the checkpoint's
    sequence number, "A mismatch" in ITEM-18 decides. For a files-only resume, "The search for a checkpoint's event" below decides all of this. Otherwise, if neither origin holds the checkpoint's event, the
    stream yields one gap item, and begins as ITEM-18 says ("A lost place"). If one does, the reader
    begins there without one for this check, except the one for a probable match (ITEM-18). "A blob that cannot be read, at a start" below has the exceptions.
  - **A checkpoint from before the first event** ([decision 0066](../docs/decisions/0066-a-checkpoint-can-hold-a-start.md)). Until the stream has yielded an event, its checkpoint is one of these:
    - *After* an event that the stream has not yielded: the event at the end for a start at the newest event, or the event with the offset for a start after an offset. A resume is the one of the point above. For the newest event, the end is the hub's, or in a files-only read that of the files. If the partition has never held an event, or in a files-only read none of the files holds one, the checkpoint is a start at the earliest event. If the hub does not say which event it is, the stream ends (ITEM-25). In every other case where a files-only read cannot name the event at the end, the stream has no checkpoint before its first event.
    - *At* the first event, for any other start, once the reader has found that event. A resume is one from a checkpoint, as in the point above, with that event as the reference in every rule and one difference: the stream has not yielded it. So the stream yields it first, once, when an origin holds it. Until the first event is yielded, a gap item has the *last known* `null`, and where a rule of ITEM-18 asks whether an origin holds a later event, or has named one, the reference itself counts too. Whether an origin holds the reference, and which sequence number is the greater, is decided as for every reference. For another event under the reference's sequence number, "A mismatch" decides, as in the point above.
    - *A start to make again:* for a start at the newest event, the earliest event in the two cases above, and nothing else. For any other start, the start as it was given, as long as the reader has not found the event for one of the other two, or if a gap item of this stream stands before that event. A resume makes that start.

    None of the three gives a merge time. A checkpoint that names an event stays until the stream yields an event, also over several runs. A start to make again turns into one of the other two as soon as the reader has found the event for it, in any run, the first one included. So on a partition that had never held an event, the checkpoint of a start at the newest event names the first event once the reader has found it. The exception for a gap item above holds here too.

  **A files-only read** ([decision 0053](../docs/decisions/0053-which-source-a-read-uses.md), point 13) has one origin, the files, in
  this rule and in ITEM-18. Its earliest event is that of the files, even if the hub holds earlier ones. A start at the earliest event begins with the first event in the order of the blobs, even if a later blob has a lower number. A start at the newest event begins right after the end of the files as the reader finds it, or with the first event that comes if none of them holds one. To find that end, it needs no blob before the one with the last event that can be read, whatever is wrong with that earlier blob. An event counts here if its block can be read, also if one of its fields cannot be used. A start at N gives `start-unavailable` only if no blob begins with the number N or a lower one. It begins as "While the reader looks for a start in the files" below says, and
  an offset is looked for in the files alone. A resume from a checkpoint that names an event begins in the files: while they trail the event, the reader waits (a stream with an end does not, ITEM-21), and
  if they have passed the event without holding it, the gap item has the reason `files-position-missing`, unless the next event shows that nothing is missing (below). If they hold another event under the event's sequence number, "A mismatch" in ITEM-18 decides, and if they show another history, "Another history" there. A start at a time T begins with the first event, in the order of the blobs, whose enqueued time is T or later, even if a later blob has such an event with a lower sequence number.

  **The search for a checkpoint's event** in a files-only read ([decision 0097](../docs/decisions/0097-capture-files-can-hold-two-histories.md)). *C* is that event, and *c* its sequence number.
  1. *Where the numbers lead.* The reader takes the last blob, in the order of ITEM-23, whose first event has the number c or a lower one. If that blob holds C, with the same sequence number, offset and enqueued time, and the sequence numbers in it rise up to C, the search is over. If it does not, or if there is no such blob, step 2 follows, and nothing else that this look has found counts: no fault, no probable match (ITEM-18), and no other event under the number c.
  2. *Where the numbers and the times lead.* Then it searches from the last blob whose first event has the number c or a lower one, and an enqueued time not later than C's. If that time cannot be used, the number alone counts. If there is no such blob, the search begins with the first blob. The blobs before that place are ruled out, with their faults. In both steps, a blob without events, or whose first event cannot be read, is not such a blob.
  3. *How far.* It goes through the events from there on, in the order of the blobs and of their events. It ends at the first event with the number c or a greater one, or with the last blob. A blob that cannot be read, or not to its end, does not end it. A sequence number that does not rise inside a blob does. The blobs behind that place then count only for a fault: one that has changed or gone since it was listed still gives the error, as long as no blob before it has an event with the number c or a greater one ([decision 0079](../docs/decisions/0079-which-files-stay-settled-at-a-restart.md)).
  4. *What comes of it.* The first of these that applies decides:
     - The search has come to C, or to a probable match of it, before one of the things in step 3 has ended it: it is over, whatever else it has met. After a probable match, the stream has the gap item with the reason `position-unproven`.
     - It has met a fault that ends every resume: the groups of "A blob that cannot be read, at a start" say which one gives the error.
     - The event with the number c is another one: "A mismatch" in ITEM-18, or the error of a field in it that cannot be used.
     - It has met an event with a number below c, a usable offset, and a usable enqueued time more than 10,000 milliseconds after C's: "Another history" in ITEM-18, with the first such event. The merge time in the checkpoint does not count.
     - It has gone past a blob that cannot be read: points 1 to 3 of "A blob that cannot be read, at a start". The *next event* is then the one with the greater number at which the search ended. If the search found no greater number, there is no next event. Point 1 also asks that it is the first event in its blob.
     - It has ended at an event with a greater number: a gap item with the reason `files-position-missing`, or none if that event has the number c + 1 and is the first in its blob, on a resume *after* C.
     - Otherwise the files only trail.

  From then on, a probable match counts as C. For a files-only resume, this search alone says whether the files hold C, hold another event under the number c, have passed C or only trail, wherever another rule asks that.

  No gap item comes before the search is over. If the reader waits without having found C, and a later listing brings blobs, the same rules hold with those blobs in their places, as long as the stream has yielded no event. Once the search has come to C, it is not made again: C stays the reference, and the step to a later blob is compared as usual (ITEM-18, "From blob to blob"). Blobs that the hub's answer has settled, or that the reader has gone past with a gap item, stay as point 2 or 3 of "A blob that cannot be read, at a start" says.

  **If the program says that the hub has no Capture** ([decision 0063](../docs/decisions/0063-a-hub-without-capture.md)), the hub is the only origin, in this rule and in ITEM-18. The reader looks there alone, for the start,
  the reference and later events. The stream has no mode change and no gap item with a reason that names the files.

  **The first event stays the first.** Once the reader has found the event that a fresh start selects, it keeps that event until the stream has yielded it, or the reader has the same one from the origin that it reads
  from: the sequence number and the enqueued time agree, whatever the offsets are. For a start at an offset, ITEM-18, "A probable match", says when a gap item comes. It does not look for the start again from a later place. If the reader comes to that event in the hub and cannot read it, the gap item comes in its place (ITEM-18, "An unreadable event"), and a later event is the first that the stream yields. The same holds for the event of a resume *at* an event.

  A failed check of continuity yields a gap item under ITEM-18, before the first event too. A blob that cannot be read yields none of its own, except at the two starts that follow; one that a check has found comes before the error (ITEM-22).

  **A blob that cannot be read, at a start.** Here, such a blob is in the archive tier, or its content is damaged: every error of CAP-33 but `unexpected-schema`, `unsupported-codec` and `limit-exceeded`. Whole blocks before a damaged one count as read. Where CAP-32 lets a decoder give `deflate-corrupt` or `limit-exceeded`, this goes by the one that it gives. Two starts can carry on without such a blob:
  - *A resume,* if the blob can hold the checkpoint's event, and the search finds neither that event nor a blob that rules this one out ([decision 0076](../docs/decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)). The *next event* is the first one in a later blob whose block can be read, also if one of its fields cannot be used.
    1. On a resume *after* an event, if the next event has that event's sequence number plus one, the stream begins with the next event. There is no gap item. Other blobs before it that cannot be read do not count.
    2. On a resume *after* an event, if there is no next event, the reader asks the hub for the partition's newest event once its listing is complete, unless the program forbids that. An older answer does not count. If the answer comes within the answer time, and is the checkpoint's event, by an exact match or a probable one, nothing is missing in the blobs of the listing that was complete before the question. After a probable match, the stream yields the gap item with the reason `position-unproven` at once (ITEM-18).
       The stream then waits for other blobs. Until the stream has yielded its first event, the reader takes each blob that is new in a later listing once, wherever it belongs in the order of ITEM-23, and goes on looking there for the checkpoint's event, by the ordinary rules: the hub can name it before Capture has written it. After that, ITEM-22's rule for late blobs holds. The answer settles the blobs of the old listing for the whole stream, as that listing had them: they can hold the checkpoint's event, but none after it. That stays so if a new blob holds the checkpoint's event and comes before one of them ([decision 0079](../docs/decisions/0079-which-files-stay-settled-at-a-restart.md)). It settles no other blob. One that appeared while the answer was on its way is new, and so is one that has another version in a later listing. A new blob that the reader needs and cannot read ends the stream (ITEM-22), also before the first event, and points 1 to 3 do not apply again. A settled blob is not needed to find where the stream begins or to yield events. After an error, ITEM-22's search for a sequence number to start at still looks at it. In a files-only read, if the first later event comes without it and is the first in its blob, that is compared with the checkpoint's event as the reference (ITEM-18, "From blob to blob"). For a read that also uses the hub, the paragraph on such a read below decides. If other events stand before it there, the gap item is `files-position-missing`, as below.
       If the hub names another event under that sequence number, this is "A mismatch" in ITEM-18, and the stream ends. In every other case point 3 applies: the hub names a lower or a higher number, its answer cannot be understood, it refuses the question, or no answer comes in time. A higher number is remembered as an event that the hub has named (ITEM-18).
    3. Otherwise the stream ends with the blob's error (ITEM-22). If the program has chosen beforehand that a resume goes past such blobs, the stream yields a gap item with the reason `file-unreadable` in the error's place. It carries on with the next event, or waits for other blobs and takes them as point 2 says. But here nothing has shown what the blobs hold that it has gone past. In a files-only read, the reader does not look at them again, except for ITEM-22's search after an error, until the checkpoint's event has been found or the stream has yielded its first event, whichever comes first. That holds also if one can be read again, or is there in another version: the gap item covers the events that are missed before the first one that the stream yields. From then on, one that lies further on is needed like any other blob, and ends the stream if it cannot be read (ITEM-22). For a read that also uses the hub, this is open (below).

    On a resume *at* an event, that event is still due, so only point 3 holds.

    In a files-only read, points 1 to 3 begin only where "The search for a checkpoint's event" above leads to them, and the next event is the one that it names.

    In a files-only read, point 1 also holds if the blob with the checkpoint's event is not in the listing any more, in place of the gap item `files-position-missing`. The next event is then the first event in the files later than the checkpoint's, and it has to be the first in its blob. If other events stand before it there, that blob does not hold the checkpoint's event where it would have to be, and the gap item stays. If the hub has confirmed the checkpoint's event, point 2 decides instead.

    A read that also uses the hub follows points 1 to 3 once the hub no longer holds the checkpoint's event. "A mismatch" in ITEM-18 comes first. Then "A lost place" there says in which origin the stream goes on, how long the reader waits for the hub, and what it remembers. Points 1 to 3 say whether there is a gap item, an error or neither, in place of the gap item there. The next event is the earliest later one that either origin holds. If there is none and the hub confirms the checkpoint's event, the reader stays live. That the hub does not hold that event, which the reader has just established, is then no reason to search again. But the checkpoint's event stays the reference until the stream has yielded an event: if the first live event has a sequence number greater than its number plus one, an event may have come and gone in between. The reader then looks in both origins for the earliest later event, as under "A lost place", and if neither has the checkpoint's event or the one with the next number, the stream yields the gap item given there. *Open:* where the stream goes on if neither origin holds the checkpoint's event and both hold the same earliest later one. By "A lost place", a live reader stays live, and a resume goes by the origin that the program reads first. This reader is both ([#40](https://github.com/pcshrosbree/spruit/issues/40)). Blobs that the hub's answer covers stay settled: this rule does not look at them again. *Open:* whether blobs that the reader has gone past with a gap item (point 3) stay settled too, if the link stalls before the first event. The search in the files can ask for them again, and end the stream with their error, or leave them alone ([#40](https://github.com/pcshrosbree/spruit/issues/40)). If the link breaks or stalls later, the usual checks are made, and "A lost place" can apply again. Suppose that this happens before the first event, that the hub has confirmed the checkpoint's event, and that neither origin holds it any more. If the earliest later event has a sequence number greater than the checkpoint's plus one, the break is reported, whichever origin brings that event: by a gap item, unless an earlier one with no *next found* still covers it (ITEM-14). *Open:* whether there is a gap item if there is no later event, or the earliest one has the next number. By "A lost place" there is one. By the hub's answer and by point 1, none is due so far ([#40](https://github.com/pcshrosbree/spruit/issues/40)). How the reader finds out that the hub holds nothing any more is open ([#40](https://github.com/pcshrosbree/spruit/issues/40)). Without a blob that cannot be read, "A lost place" in ITEM-18 holds as before.
  - *A files-only start at the newest event,* if such a blob, or a damaged block, comes after the last event that can be read, or no event can be read at all ([decision 0075](../docs/decisions/0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md)). The stream yields a gap item with the reason `file-unreadable` at once, both bounds `null`, and waits for other blobs. It has no reference, so the first event after that gets no second gap item, and it has no checkpoint before its first event. A new blob that comes before the last blob that could not be read at the start, in the order of ITEM-23, is left out, and the reader warns: the end of the files is taken to be in that last blob. That last blob itself is left out too, for the whole stream, if a later listing has it in another version. The reader warns once for it. Blobs without events behind it do not count.

  At these two starts, some faults of the blobs that would be passed over end the stream, whatever the program has chosen: one that has changed or gone since it was listed, a request that fails, a right that storage refuses, a limit that is exceeded, and a schema or codec that the reader does not accept. Blobs that are ruled out do not count. The others fall into three groups, and the first group that has a blob decides: blobs that have changed or gone; blobs with any other of these faults; and, if the stream has to end, blobs that cannot be read. Within the group, the first in the order of the blobs gives the error, whatever the order of the search. On a resume, the groups hold also if no blob is in the archive tier or damaged, and a sequence number before the checkpoint's event that does not rise is a fault of the second group. Only blobs that can hold the checkpoint's event count. Once the checkpoint's event has been found, or the stream has yielded its first event, ITEM-22 holds for every blob that the hub's answer has not settled, and for the rest of the same one.

  **While the reader looks for a start in the files, only some faults count.** Decision [0070](../docs/decisions/0070-a-file-that-cannot-be-read-ends-the-read.md), point 10, gives these rules, except the one on which blobs the event of a checkpoint rules out, which is this page's, and the one for an offset, which [decision 0093](../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md) changes:
  - *For a start at sequence number N,* a later blob whose first event has the number N or a lower one rules out every earlier blob. A failure in a blob that is ruled out does not end the stream. If the reader cannot rule out a blob that it cannot read,
    the stream ends with the error. Of several such blobs, the first in the order of the blobs gives it, whatever the order of the search. If any blob begins with such a number, there is no gap item with the reason `start-unavailable`. If the files hold two histories, and a blob of the later one begins with N or a lower number, the reader does not look at the earlier one, and no item says that it may have such events too ([decision 0097](../docs/decisions/0097-capture-files-can-hold-two-histories.md)).
  - *For the event of a checkpoint,* a later blob whose first event has its sequence number or a lower one rules out every earlier blob, and a failure in one of those does not end the stream. In a files-only read, "The search for a checkpoint's event" above says instead which blobs are ruled out. For a blob that is not ruled out and cannot be read, "A blob that cannot be read, at a start" above holds.
  - *Of the events before a start at a sequence number or a time,* and of those before a checkpoint's event, the reader judges the sequence numbers, and for a time the enqueued times too. That holds only for events in a blob that is not ruled out. If one of these cannot be used, or a number does not rise, the stream ends with the error; on a resume, the groups above say which error that is if there are several. Suppose that a sequence number does not rise before the reader has met the checkpoint's number or a greater one, and that another event under the checkpoint's number stands behind it in the same blob. That event is no mismatch (ITEM-18) and gives no gap item: the stream ends with the error for the number that does not rise. Any other fault in such an event does no harm.
  - *In a blob, a search for a sequence number ends at the first event that has it or a greater one,* in the order in which the events are stored. That holds for a start at N and for the event of a checkpoint. An event behind a greater number than the one that is looked for does not count for the search, whatever its own number is: it does not confirm the checkpoint's event, it is no mismatch (ITEM-18), it rules out no earlier blob, and it does not show that N is not earlier than the earliest event. Where this specification says that a blob or the files hold the event of a checkpoint, or another event under its number, such an event is never meant. Which faults end the search is said above. From the first event that is due, CAP-3 and ITEM-22 say what comes out and where the stream ends. Suppose that a blob holds 9, 12 and 10, that 9 is not later in time than the checkpoint's event 10, and that the blob has no other fault. A files-only read that resumes after event 10 yields a gap item with the reason `files-position-missing`, from 10 to 12, then event 12, and ends with the error at 10, whose number does not rise. One that starts at number 10 yields event 12 without a gap item, and ends with the same error.
  - *For an offset,* only the offsets count, and the numbers too if the start carries one, and the search goes on in the next blob after one that cannot be read, unless a request failed, as said above. The event that has the offset is not compared with the one before it in its blob. So a stream that starts at that offset begins with it, also if its sequence number does not rise ([decision 0131](../docs/decisions/0131-a-start-at-an-offset-where-the-number-does-not-rise.md)).
  - *The event of a checkpoint, and the one that the search for an offset has found,* need a sequence number, an offset and an enqueued time that can be used, also if the stream starts after them.
  - *From the first event that is due,* CAP-3, EVENT-4 and EVENT-5 hold in full, but for that one comparison at an offset.
  - *Before a block has been decoded whole,* what the reader learns from its first bytes only guides the search. It yields no gap item, and no sequence number for an error.

  This assumes that, within one history of the partition, the sequence numbers of one blob end before those of the next begin ([Seeking](../docs/design/reader.md#seeking)). In a search, the reader looks at whether numbers rise only inside each blob. It does not notice if two blobs overlap, except as "Another history" in ITEM-18 says. A stream that goes from one such blob to the next ends with an error (ITEM-18, "From blob to blob").

  Open:
  - **What a fresh start does without the hub's answer,** where the points above do not say it, as they do for an offset. If the reader needs that answer to know which event the start selects, it waits for the answer time ([decision 0067](../docs/decisions/0067-the-readers-set-times.md)). What follows if none comes is open, but for a start at the newest event, where the stream ends (ITEM-25)
    ([#28](https://github.com/pcshrosbree/spruit/issues/28)), and how it finds a time in the files
    ([Seeking](../docs/design/reader.md#seeking), [#10](https://github.com/pcshrosbree/spruit/issues/10)). With that, it is open which blobs a start at a time can do without: the first event at T or later could be in an earlier blob that cannot be read.
  - **Blobs whose order is not that of the events or of the histories** ([#18](https://github.com/pcshrosbree/spruit/issues/18)). An earlier enqueued time in a later blob does not show that by itself, since a clock can go back. For blobs in order whose sequence numbers overlap, the rules above hold ([decision 0097](../docs/decisions/0097-capture-files-can-hold-two-histories.md)). A start at a sequence number can then pass over an event that the files hold, and say nothing. Suppose that a blob holds 100 to 110 and the next one 50 to 60. For a start at 105, the second rules out the first, and the reader finds no event.
  - **A checkpoint that names an event without its enqueued time,** such as one imported from the Event Hubs SDK's
    processor. Invariant 4's check compares the sequence number, offset and enqueued time, so
    such a reference cannot be confirmed on the first resume; what the reader does then is
    [#31](https://github.com/pcshrosbree/spruit/issues/31)'s.

### What is not an item

- **ITEM-20. Warnings and telemetry** go to logging and metrics, not into the stream
  ([#35](https://github.com/pcshrosbree/spruit/issues/35)). That covers decision 0019's warnings for dropped
  and replaced values.
- **ITEM-21. The end of the stream.** A partition stream ends with an error, or when the consumer cancels it.
  The read of one Capture file in memory is not a partition stream. It ends normally where a sound file ends ([decision 0039](../docs/decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md), point 4). It yields no gap item, also before an error, since it makes none of the checks that find a break ([decision 0070](../docs/decisions/0070-a-file-that-cannot-be-read-ends-the-read.md), points 5 and 6). Its error names no new start, since no file comes after it (ITEM-22).
  A files-only read can also be given an end ([decision 0064](../docs/decisions/0064-a-read-can-end-when-it-has-caught-up.md)). Its reader then lists the
  partition's blobs once, when the stream starts, and for this stream those are all the files there are. ITEM-14 to ITEM-19 hold as for every files-only read, with one
  difference: where the reader would wait for a later blob or list again, the stream ends normally instead, without an error and with no item that says so.
  So it yields no `files-stalled`, and it can end normally without an event. An event that the start selects is yielded,
  even if it is the last in the list. A gap item with no *next found* can be the last item before a normal end. A
  list that cannot be read in full, or not within a set limit ([#28](https://github.com/pcshrosbree/spruit/issues/28)), is an error. A blob of the list that is gone or changed when the reader needs it cannot be read (ITEM-22). No other partition stream ends normally. An error is not an item, and the stream
  yields nothing after it. In .NET the enumerator throws and is finished. In Rust the `Stream`
  yields one `Err` and then ends; the four cases of
  [decision 0008](../docs/decisions/0008-pull-based-primary-api.md) are the stream's `Ok`
  values. A cancellation is not an error, in either language.

  The helper of [decision 0058](../docs/decisions/0058-a-run-and-how-it-saves-stops-and-fails.md) reads for a program. When it
  stops, or a partition or group has a new owner, it cancels the stream and gives the program a normal end in
  place of that cancellation. That record calls the helper a run. On this page a run is still one reading of a
  partition, and the helper can make several, one after the other or at the same time.

- **ITEM-22. A blob that cannot be read** ([decision 0070](../docs/decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)). If the reader needs a Capture blob to find the start, to make a check that it has to make, or to yield events, and cannot read it, the stream ends with an error, except where ITEM-19 lets a start carry on. The events that are due before the fault come first, as
  [CAP-3](capture-file.md#reading) says. A search for an offset goes on instead, unless a request failed (ITEM-19).
  - *Gap items.* The failure itself yields none, except where ITEM-19 puts one in the error's place. One for a break that a check has found comes first. A check has found a break as soon as the fields that can be used show it, in whatever order the reader looks at them. A check that the failure leaves undecided yields no gap item. A mismatch is as in ITEM-18, and needs all three fields of both events.
  - *The error's kind* tells a program what can help: *a request failed*, so another try can; *somebody has to act*, such as for a refused right, a limit of the program's, a blob in the archive tier, an answer that is not what was asked for, or a listing without an end (both in ITEM-24); or *the blob cannot be used*, because it is damaged,
    has a codec or a schema that the reader refuses, an event that cannot be used or a sequence number that does not rise, or has changed or gone since it was listed.
  - *What it says.* Where the fault is ([CAP-33](capture-file.md#errors)); the sequence number of the last event that the stream yielded, if there is one; and, for a blob that cannot be used, a sequence number at which a new read can start
    behind the blob, if the reader finds one: that of the first event in the next blob that holds events, by the list that this stream has. The reader looks for it after the failure, and gives up at the first thing that goes wrong, or when the consumer cancels ([decision 0104](../docs/decisions/0104-rare-moments-of-a-storage-request.md)). It names none if that first event cannot be used, or if the reader cannot read that blob to the end of the block that holds it. On the way there, it passes over blobs that it can read and that hold no events. If it cannot read a blob on the way, it gives up. A fault further on in the blob with the event does not count. If the stream has yielded an event, the number has to be greater than that event's, or the error gives none. A stream that starts there leaves out what lies before, and does not report it.
  - *Where the numbers begin again,* the error names another number, in place of the rule above ([decision 0097](../docs/decisions/0097-capture-files-can-hold-two-histories.md)). This is for a files-only read that ends because the first event of a blob has a sequence number not greater than that of the event before it, by "From blob to blob" in ITEM-18. If that first event has a usable offset, and a usable enqueued time later than that of the event before it, the error gives its own sequence number. Any later time is enough. The number can be equal to or lower than that of an event that the stream has yielded. In every other case the rule above holds, by which the error can also give none.
  - *A blob's length and version.* If fewer bytes arrive than were asked for within the length that storage gives, the request failed. If the blob itself ends inside its header or a block, it is damaged. If a part, the first one included, is not of the version that was listed, by the mark that storage gives (its ETag), the blob has changed, whatever the length of that part. It can change, go or be moved to the archive tier while the reader is in the middle of it. Then the bytes of the listed version count that have arrived without a hole, from the place where the reader began in the blob, and nothing behind them. The decoder goes through them as always: events that are due come out, and a fault that it meets decides. Only when it needs a byte that is missing does the stream end with the error. A failure in reading ahead does not overtake an earlier part that is still on its way or is tried again. How far the reader has got depends on the size of the parts, on reading ahead and on timing, so two streams, also one of each language, can have a different number of events before that error. If the same bytes have arrived and the same failure follows, they give the same result, except where this specification expressly allows a difference ([decision 0083](../docs/decisions/0083-a-capture-file-that-changes.md)).
  - *No failure,* but a warning: a listing that succeeds and in which no name is that of a blob of the partition, which counts as an empty list of files; a name that almost fits (ITEM-23); and a new blob that comes before one from which this stream has already yielded an event, in the order of ITEM-23. The reader does not read that blob. A blob that a later listing has in another version counts as a new one, at the same place in the order. If it is the last blob from which this stream has yielded an event, the reader does not read it either, and warns once for it, in however many listings and versions it comes back ([decision 0083](../docs/decisions/0083-a-capture-file-that-changes.md)). As long as the stream has yielded no event, the rules of its start hold for such a blob, as for any new one (ITEM-19). At a files-only start at the newest event, ITEM-19 leaves out one more kind. A blob without events, or one that was only looked at in a search, does not count here.
  - *Open:* what a blob's failure means in a check that the reader makes by choice, except that the stream goes on after a request whose limit is over (ITEM-24).

  | `error` in the canonical form | The stream ends because |
  | --- | --- |
  | A name of [CAP-33](capture-file.md#errors) | A Capture file has that fault |
  | `enqueued-time-unusable`, `offset-unusable` | An event has no usable enqueued time or offset ([EVENT-4 and EVENT-5](event-model.md#fields)) |
  | `sequence-number-unusable` | A live event has no usable sequence number ([EVENT-5 and EVENT-20](event-model.md#fields)) |
  | `sequence-number-not-rising` | An event's sequence number is not greater than that of the event before it, in the same blob or from one blob to the next with events (ITEM-18, "From blob to blob") |
  | `file-changed`, `file-gone` | A blob has changed since it was listed, or is no longer there |
  | `file-in-archive-tier` | A blob has to be restored first |
  | `offset-not-found` | The search for an offset has looked everywhere and has found no event that fits the start (ITEM-19) |
  | `position-mismatch` | An origin disagrees, or the two origins offer different events under one number and no reference tells which is right ("A mismatch" in ITEM-18). Or the files show another history ("Another history" there) |

  The last two and `sequence-number-unusable` are names in the test data and not public names. `position-mismatch` is also the reason of a gap item (ITEM-18). They are not the same: the gap item reports a disagreement when it is found, and the error ends the stream because of it. That can be right after the gap item, or later, and then no second gap item comes. If the disagreement never ends the stream, the gap item alone reports it.

### The partition's blobs

- **ITEM-23. Which blobs are the partition's, and their order** ([decision 0081](../docs/decisions/0081-several-capture-files-of-one-second.md) and [decision 0089](../docs/decisions/0089-further-files-of-one-second-count-in-every-name-format.md)). A blob's name decides both. The reader opens no blob for it.
  - *A blob belongs to the partition* if its whole name is the name format, filled in; then nothing, or `_` and a whole number from 1 on without a leading zero; then `.avro`. The number has no upper limit, and such an ending counts in every format. The format is filled in with this namespace, hub and partition, and with the digits 0 to 9 for the date and time: four for the year, and two for each other field. A partition's number has no leading zero. The reader does not check whether a date exists. An entry that storage lists as a folder is no blob, whatever its name. In the two runs that showed it, Capture put such an ending right before `.avro` of every further file with the same second in its name: in the default format, and in one that ends with the partition. That it does so in every other format is an assumption.
  - *The order of the blobs* is that of the date and time in their names, from the year down to the second, whatever the format's own order is. Blobs of the same second come in the order of their endings: first the one without, then by the number, as a number. The order in which a listing gives the names does not change this. A new blob of the second of the last one can always come. So a reader that lists again looks once more at the second of the last blob from which the stream has yielded an event. Behind empty blobs, that second can lie further back than the last one listed. ITEM-22 decides about a new blob that comes before that last one with an event.
  - *A number that is left out,* or an ending without the plain name, is no fault. ITEM-18, "From blob to blob", decides whether events are possibly missing.
  - *A name that almost fits* is passed over, and the reader warns with the name. It does so once for each name in a stream, and not at each listing. It remembers a limited number of such names. If there are more, it says so once, and warns about no further name in that stream. A name that does not belong to this partition almost fits if one of these holds:
    1. It begins with the format, filled in whole for this partition, and could not belong to another partition or another hub of the namespace. If the format ends in the partition, a digit must not follow, except behind partition 0, and if it ends in the namespace, no letter, digit or hyphen: names of others go on so. What then follows does not matter. Examples of names that almost fit are `14_01.avro`, `14 (1).avro`, `14.avro.bak` and `14`.
    2. It would belong to this partition if a `_` and one or more digits right behind the second were taken out, and it does not belong to another partition of this hub as it stands. This holds also if the name can belong to another hub.
  - *How the warning writes such a name* ([decision 0108](../docs/decisions/0108-file-names-in-a-listing.md)). The warning writes the part of the name that fits the format as it is. Of the rest it takes the bytes in UTF-8 up to the first `?` or `#`, and at most 32. It writes a tab, a carriage return and a line feed as `\t`, `\r` and `\n`, puts a `\` before `'`, `"` and `\`, and writes every other byte that is not printable ASCII as `\x` with two small hexadecimal digits. If something was left out, the warning says so. The part that fits ends where the filled-in format ends, before any ending and before `.avro`. The 32 bytes are counted before they are escaped, so a character of several bytes can be cut in the middle. A name that almost fits by the second point alone holds only the format, `_`, digits and `.avro`: it is written as it is, up to the last whole character within 1,024 bytes. The sign for something left out is `...` behind the name.
  - *A folder* ([decision 0122](../docs/decisions/0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md)). An account for Data Lake Storage can have real folders, and a listing shows one like a blob without a byte. So the reader asks storage about an entry if its name is that of a blob of the partition, by the first point, and the listing gives it the length 0 or no length. It does so before it reads the entry or warns about it, and it asks about no other entry. So a folder whose name only almost fits gives the warning for such a name. If a listing has a name more than once, the reader asks once, and the answer holds for each of these entries that has no length above 0. The question is a request for the entry's properties, which counts as one for a part of a blob (ITEM-24).
    - *It is a folder* if the answer has the status 200 and the header `x-ms-resource-type` once, with the value `directory`, in small or capital letters. The reader leaves it out without a warning.
    - *It is a blob* after any other answer with the status 200: if the header is missing, comes twice, is empty, or has the value `file` or one that the reader does not know.
    - *Any other answer* is as if the blob could not be read (ITEM-22). After a 404, whatever its error code is, the blob has gone since it was listed. That differs from a request for a part, where only `BlobNotFound` says so. After any other status of success, the answer is not what was asked for, and somebody has to act. Which answers are tried again is in ITEM-24.
  - *One name twice* ([decision 0108](../docs/decisions/0108-file-names-in-a-listing.md)). Folders are left out first. If a listing, over all its pages, then has the same whole name more than once, that is one blob, and its last entry counts, with its version and its tier.
  - *Every other name* is passed over without a word.
  - *A refused format.* A format is refused when the program sets it if one name could belong, by the first point, to a partition of this hub and to another partition, or to one of another hub in the namespace. The other hub can have any name made of the characters that [Event Hubs allows](https://learn.microsoft.com/azure/azure-resource-manager/management/resource-name-rules#microsofteventhub), beginning and ending with a letter or a digit, whether there is such a hub or not. Its length does not count, and neither does the size of a partition's number. If the format does not end with the second, it is refused too in two cases: if a plain name of this hub could be one of another partition, or of another hub in the namespace, with an ending right behind the second and none before `.avro`; and if a name of this hub with an ending before `.avro` could be such a one of another hub in the namespace. Other namespaces and other formats do not count either. A format is also refused if it does not have each of its nine fields exactly once, or has a `{` or `}` outside them. Which other characters it cannot have is in [decision 0059](../docs/decisions/0059-a-hubs-settings-are-plain-data.md). It is refused too if a part of it between two slashes, or the part before the first slash, is only `.` or `..` ([decision 0111](../docs/decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)). An address with such a name means another blob. Behind the last slash, such a part does no harm, since `.avro` always follows. A format with a control character is refused as well, wherever the character stands ([decision 0122](../docs/decisions/0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md)). These are the characters of Unicode's category Cc: U+0000 to U+001F, and U+007F to U+009F. The reader does not cut such a character off.

  The cases in [`testdata/names/`](../testdata/names/README.md) show these points, but for how often the reader warns, and which entry counts if a name is listed twice. What an answer to the question about a folder means is in [`testdata/answers/`](../testdata/answers/README.md).

### Requests to storage

- **ITEM-24. A request that fails or gets no answer** ([decision 0085](../docs/decisions/0085-how-long-spruit-waits-for-storage.md), made more exact by [decision 0093](../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md)). This is about a page of a listing and a part of a blob, each with the token for it. A request for a blob's properties follows the rules for a part on its token, its tries, the waits between them and its limit. What its answer means is in ITEM-23. The *limit* is a setting of the hub: five minutes by default, another time, or none. Another time has to be longer than zero, or it is refused, and in .NET so is one that its timers cannot take, of more than 4,294,967,294 milliseconds. The reader checks it when the program sets it. Each page and each part has the limit by itself.
  - *What the limit covers.* All tries, the waits between them, the token, and the wait for room in memory, also for a listing that looks for new blobs. A request that needs room gets it before it starts or joins the fetch of a token. It does not count between two listings, or while the reader waits for a new event.
  - *When it begins.* When the consumer asks for an item that needs the page or the part, or when it shows later that the item needs it. From then on it runs without a pause, whatever the consumer does, also if it gives up its wait for the item. When it begins for a request that no item needs, such as one for a check by choice, is open.
  - *A part that the reader fetches ahead of that* has a time of its own, as long as the limit. It begins when the reader has room in memory for the part. If that request fails, it is no failure for the stream: the reader stops, and asks afresh when the part is needed. If an answer shows that the blob has changed, has gone or is in the archive tier, ITEM-22 holds, whether the request succeeded or not. The full limit begins when the part is needed, also if the reader is still trying at that moment. It then stays the same request: the try or the wait that is under way goes on, and its number and the count of failed tries stay. If the request had failed before, the one that is made then is a new one. A page of a listing has one time only.
  - *What is tried again.* A connection that cannot be made, also if it is refused at once or the server's certificate is refused; a connection that breaks; 30 seconds without a byte, or in Rust without all headers of the answer (below); an answer that breaks off, or whose bytes are not HTTP; an answer with more headers than the reader takes, which counts as one that breaks off ([decision 0120](../docs/decisions/0120-how-spruit-reads-storages-answers.md)); no token; a name server that does not answer; the name of the storage account that is not found; and the HTTP answers 408, 429, 500, 502, 503 and 504. If the system does not tell the two failures of a name apart, it counts as a name that is not found. Any other answer that is no success fails at once. So does an answer to a request for a page of a listing that says success and cannot be read as a whole page, such as a page of a proxy, or one that was cut in a way that HTTP does not show ([decision 0104](../docs/decisions/0104-rare-moments-of-a-storage-request.md)). The strategy hears that this try was answered. The error says what is wrong, and its kind is *somebody has to act* (ITEM-22). Such an answer never counts as an empty listing. In .NET, the second request that signing in can need is part of the same try. A token for storage is not tried again until a request of the hub has had one, and neither is the account's name until the name server has given an address for it to a request of the hub, also if connecting then fails. Each of the two counts by itself, for all streams of the hub and as long as it is open. A token for the live hub counts for neither ([decision 0087](../docs/decisions/0087-when-a-file-read-is-refused-and-how-long-a-success-counts.md)).
  - *What a page of a listing has to look like* ([decision 0120](../docs/decisions/0120-how-spruit-reads-storages-answers.md), [decision 0121](../docs/decisions/0121-four-odd-kinds-of-page-in-storages-list-of-files.md) and [decision 0122](../docs/decisions/0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md)). It is one XML 1.0 document in UTF-8 without a document type. If it has a declaration, that names version 1.0. The outermost element is `EnumerationResults`. Right in it stand one `Blobs` and at most one `NextMarker`; an empty one, or none, means that this is the last page. `Blobs` holds `Blob` elements and nothing else. Right in each `Blob` stand one `Name`, which is not empty, and one `Properties`, and right in `Properties` at most one each of `Etag`, `Content-Length` and `AccessTier`. The order does not matter. A length is a whole number from 0 to 9,223,372,036,854,775,807. `NextMarker`, `Name` and those three hold text and no element. Everywhere else in the list, only white space, comments and processing instructions stand between the elements. White space there is not written as CDATA. A page is unreadable if it is not so, or if one of these holds:
    1. A `Blobs`, a `Blob` or a `NextMarker` stands in any other place, also inside an element that the reader does not know. It could be a file, or the way to the next page.
    2. The page has an XML namespace: any `xmlns`, also an empty or an unused one, or an element or attribute with a prefix.
    3. It has more than 16 levels of elements. `EnumerationResults` is the first.
    4. It has a character that XML 1.0 does not allow, wherever it stands, also written as a number.

    Everything else that the reader does not know is passed over, with all that is in it. That includes the other names above in a wrong place. Text inside an element that the reader does not know is passed over with it. This rests on two things: the reader asks neither for the blobs' metadata nor for names up to a delimiter. A name with `Encoded="true"` is in percent form and is decoded once. Spaces at the ends of a name belong to it. If the ETag stands in one pair of quotes, they are taken off. One that is empty, or has a quote in any other place, counts as none. So does one with any character but the visible ones of ASCII: a space, a line break or an `é`, for example. HTTP has no place for the first two in an ETag, and does not say which bytes the third one is. The list says that a blob is in the archive tier only if its `AccessTier` is `Archive`, letter by letter. With any other text there, or none, the reader tries to read the blob. The reader looks at no other attribute. The limits on a page's entries and bytes are those of each implementation ([decision 0072](../docs/decisions/0072-the-storage-library.md), point 10).

    Six things are left to each implementation, which may take or refuse them:
    1. other XML that is not well-formed;
    2. white space between the elements that is written as a number;
    3. a name that is nothing but white space;
    4. more than 65,536 bytes from one `<` to the next, or from the last one to the end;
    5. an element that the reader does not need, if the storage library under it knows the element and cannot read its value;
    6. a length of zero that is written with a minus sign, `-0`.

    If the answer has an invalid `Content-Length`, it counts as one that broke off before its first byte, whatever its status is. What invalid means is the same as for a part (below). So a refusal with such a length does not say what storage has refused, and a whole page with one is not used.

    Only an answer with the status 200 brings a page. After any other status of success, the request fails as after an unreadable page, also if the page could be read. Somebody between the reader and storage may then have changed it, as the status 203 says of a proxy, and may have left out a blob. At the end of the listing, nothing would show that.
  - *The 30 seconds without a byte* run from when the reader hands the request to the network, and begin again whenever bytes of the answer come. So connecting and the first byte share the first 30 seconds. A byte that does not make the answer whole, and comes at the very moment when they are over or later, does not begin them again, also if the reader sees it first. In Rust, connecting and all headers of the answer share them, and then each piece of the body begins them anew, since the HTTP client reports the headers only when all of them are there ([decision 0111](../docs/decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)). Fetching a token has no such time. Only the early fetch of a new one before a try has a time of its own, as long as the old one is valid (below). While a token is fetched in the middle of a try, which only .NET does (below), the 30 seconds do not run, and they begin anew when the request is sent again. The reader waits for a token as long as a request needs it. Then it stops waiting, and asks the credential to stop where that is possible.
  - *A token that is needed before a try* is the same for all requests of the hub that wait for one: if one is being fetched, a request that needs one joins that fetch. For a strategy, fetching it is one request of its own. It goes on as long as one of the others needs it. A cancellation or the end of a limit ends only the waiting of the request that it belongs to. If the strategy grants a wait for the token that would end at or after the limit of one of them, that one fails at once with the same error as when its limit is over, with its own time and count of tries. If that is so for all of them, the fetch ends. For one that joins during such a wait, the rest of the wait counts. If one of them leaves during a wait that was granted, the wait goes on for the others. If no token comes, each of them has failed by itself. *A token that storage demands in the middle of a try* is fetched only in .NET. It belongs to that try alone. It is never the shared one, and no strategy is asked about it. If it does not come, the try has failed. In Rust, the reader never sends storage a second request inside a try ([decision 0124](../docs/decisions/0124-when-storage-refuses-a-token-or-a-token-has-run-out.md)): after any 401, whatever that answer demands, the request ends as after every other answer that is not tried again. The one exception is a 401 that counts as an answer that broke off, since its `Content-Length` is invalid (below, under "An answer that is not what was asked for"). So the credential has to be made for the storage account's tenant.
  - *A token that has already run out when it comes,* by the machine's clock, is fetched once more before the try goes out ([decision 0124](../docs/decisions/0124-when-storage-refuses-a-token-or-a-token-has-run-out.md)). For a strategy, that is a request of its own. If it brings no token, the request that needed it fails with "no token". If the next one has run out too, the try goes out with it all the same, and storage decides. The reader looks for a token before it asks the strategy about the try, and this second fetch follows at once, still before that question. After the wait that the strategy has granted, the reader doesn't look again if the token that it holds is valid, or if it is still the one with which the first look ended and had run out then already. Otherwise the reader looks again, with a second fetch of its own. A token that storage has refused is no longer held. *Open:* whether it also looks again after a "no" of the strategy, if it still holds a token that had run out when it came ([#106](https://github.com/pcshrosbree/spruit/issues/106)). The machine's clock can be the one that is wrong. What counts is the moment when a request that waits for the token first looks at it, and not the one when the credential gives it. So a token that runs out in between counts as one that had already run out. A request that a cancellation or its limit has ended starts no second fetch ([decision 0126](../docs/decisions/0126-rare-moments-of-a-token-for-storage.md)): for it, the reader neither asks the strategy nor calls the credential. Others that still wait can start one. All this is for when the reader holds no valid token. If the one that it holds is still valid, a token that has already run out never takes its place: the reader uses the old one, and the attempt counts as one that brought no new token. What counts there is the moment when the reader decides whether to store the new token, right after the strategy's `Ended`. For a strategy, that try was answered.
  - *A token that storage has refused.* If a request ends with "refused" and the status 401, the reader drops the token that it holds for storage, and the next request that needs one fetches it, as if there had been none. It drops it only if that is still the token with which this request went out first, since another request can have brought a newer one meanwhile. It drops it also if a try has ended with the 401 and the request ends for another reason at that moment: a cancellation, the end of its limit, or a fault in the program's own strategy. The program then hears of that other reason. After a 403 the token stays. In .NET it stays too if the second request of a try succeeds. The credential can give the same token again, and the reader uses it then.
  - *A token that is about to run out* ([decision 0107](../docs/decisions/0107-when-spruit-fetches-a-new-token-for-storage.md)). Before each try, and before it asks the strategy about that try, the reader looks at the token that it holds for storage. If less than five minutes are left by the machine's clock, it fetches a new one, and the requests share that fetch as above. While the old token is valid, the following goes before the other points here:
    - *One attempt has to do.* If it brings no new token, the requests that waited go on with the old one. They do so at once if the strategy refuses the attempt, asks for a wait of more than zero, or says "no". A wait that it had granted then counts as abandoned, and the 100 milliseconds do not follow.
    - *The attempt gets at most 30 seconds,* whoever joins it. If it is cut off, it has failed for the strategy. The reader asks the credential to stop, and drops a token that comes later. In Rust, a credential that blocks its thread cannot be cut off.
    - *If the reader looks at the time late,* for example on a busy machine, more than one thing can have happened by then ([decision 0126](../docs/decisions/0126-rare-moments-of-a-token-for-storage.md), point 7). The first of these that fits counts:
      1. The credential gave a token within the 30 seconds: the try was *answered*.
      2. The credential said within the 30 seconds that there is no token: the try has *failed*.
      3. When the 30 seconds were over, at least one request still had time left, and that request has not been cancelled by now: the try has *failed*, and a token that came later is dropped.
      4. Anything else: the try was *abandoned*. Everybody has been cancelled, or the last limit was over before the 30 seconds or at the same moment.

      After a failed try, the pause below follows, also if everybody has been cancelled by now. After an abandoned one, none follows. After an answered one, it follows only if the token has less than five minutes left or has run out. Once the reader has acted on a cancellation, a limit or the end of the 30 seconds, what it finds later changes nothing.

      The list is about the fetch that the requests share. A request that is cancelled, or whose limit is over, ends by that at its next step at the latest, also if a token has come. In Rust, the reader acts on a cancellation at once, when the program drops the request.
    - *The next attempt begins 30 seconds later at the earliest,* for the whole hub. That counts from the end of one that brought nothing, and from the moment when the credential gave a token with less than five minutes left. Such a token is used, also if it is the same one as before, but not one that has already run out (above). Until then, requests use the token that the reader holds, without asking. If no attempt went out, or if it ended because nobody waited for it any more, there is no such pause.
    - *A request with 30 seconds or less left of its limit* neither begins nor joins an attempt, and uses the old token. The reader looks at this once.
    - *If the old token runs out during an attempt or a pause,* the other points hold from that moment on. An attempt that is under way goes on, and is not cut off after 30 seconds. If it fails, that is the first failed try. The same holds if storage refuses the old token during an attempt: that attempt goes on, within the limit of each request that waits for it.
    - *After a wait that the strategy has granted,* only a token that has run out, or that storage has refused meanwhile, is renewed. An exception of `WaitBefore` or `MaySend` comes out as always, also while the old token is valid. A lack of memory is no failed attempt, and ends the read.
  - *How long storage asks to wait* ([decision 0120](../docs/decisions/0120-how-spruit-reads-storages-answers.md)). The reader takes such a wait only from an answer after which there may be another try. The first of these that makes sense counts:
    1. `retry-after-ms`, in milliseconds;
    2. `x-ms-retry-after-ms`, in milliseconds;
    3. `Retry-After`, in whole seconds;
    4. `Retry-After` as a moment, in the first of [HTTP's three forms](https://www.rfc-editor.org/rfc/rfc9110#section-5.6.7), such as `Sun, 27 Dec 2026 10:00:00 GMT`. The wait then lasts until that moment, by the date and time that the reader is given. HTTP says that whoever reads such a moment must accept all three forms. The reader departs from that: a moment in one of the two old forms makes no sense to it.

    A number makes sense if it has digits from 0 to 9 and nothing else. More than 922,337,203,685 seconds or 922,337,203,685,477 milliseconds count as that many. Zero, or a moment that has passed, makes sense too, and means that storage asks for no wait. A header that makes no sense, or that comes more than once, counts as absent.
  - *What the error says of an answer* ([decision 0120](../docs/decisions/0120-how-spruit-reads-storages-answers.md)). If there was an answer, the error has the HTTP status, and the error code from the header `x-ms-error-code` if it is one of these, letter by letter: `BlobNotFound`, `BlobArchived`, `BlobBeingRehydrated`, `ContainerNotFound`, `ContainerBeingDeleted`, `ResourceNotFound`, `AuthenticationFailed`, `AuthorizationFailure`, `AuthorizationPermissionMismatch`, `InsufficientAccountPermissions`, `InvalidAuthenticationInfo`, `NoAuthenticationInformation`, `AccountIsDisabled`, `ContainerDisabled`, `InternalError`, `OperationTimedOut` or `ServerBusy`. Any other code is left out, since it is text that the reader does not control. If `x-ms-error-code` comes more than once, the reader ignores it. The error also has the id from the header `x-ms-request-id` if that is 36 characters long, in five groups of 8, 4, 4, 4 and 12 hexadecimal digits with hyphens between them, and nothing else ([decision 0072](../docs/decisions/0072-the-storage-library.md), point 11). Large and small letters count alike, and the error writes small ones. An id in any other form is left out, and so is one whose header comes more than once. A code can be added here without a decision record.
  - *How long the reader waits before another try.* A wait has to end before the limit. The default strategy ([decision 0093](../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md)) draws a random time between half of a ceiling and the whole of it. The ceiling is 1 second at first, and doubles up to 30. If storage has asked for a longer wait than the one drawn, the reader takes that, and adds something at random: up to a fifth of it, or up to what still leaves ten seconds, if that is less. If nothing is left for it, it adds nothing. If this wait would leave less than ten seconds, and 10.5 seconds or more are left, the reader shortens it, so that ten seconds are left when the wait ends. It does so also if the longer wait would fit. If the shortened wait would be less than storage has asked for, it waits exactly as long as storage has asked. A wait that then does not end before the limit fails the request at once. Suppose that 25 seconds are left, and that the reader has drawn 28. If storage has asked for no wait, or for 12, it waits 15; for 18, it waits 18; for 25, the request fails. With 10.4 seconds left and 28 drawn, the request fails too, and so it does with 8 left if storage has asked for 5. If the default strategy's wait is too long, it answers with that wait all the same, also when another strategy asks it. The reader finds it too long, and the other strategy hears that it was abandoned. For a strategy of the program's own, every wait that does not end before the limit fails the request. If no time is left when a try has failed, the request has failed, and the strategy is not asked again.
  - *A strategy of the program's own* takes the place of that one ([decision 0086](../docs/decisions/0086-a-program-can-bring-its-own-retry-strategy.md)). The reader asks it before every try, the first one included, how long to wait, and tells it how much time is left, or that there is no limit. For a shared token, that is the longest time that any request waiting for it still has. A request for a blob's properties counts as one for a part. If the strategy gives up, the request fails at once, and no try goes out. If that is before the first try, the error says that the strategy refused the request. After failed tries, it says that the strategy gave up, and gives the last failure and the count. If the strategy refuses the request for a token, or gives up on it after failed tries, each request that needs the token fails with "no token", and the error adds which of the two it was, and the count of that request's own tries. The strategy chooses the waits, also a shorter one than storage names. A wait below zero counts as zero. In .NET, if a strategy asks for a wait longer than a timer allows, the reader divides it into shorter waits. The request's limit still applies. A bridge from a retry policy of the Azure SDK refuses a number of retries below zero when it is made. For a request that the stream needs, if a method of the strategy throws in .NET, or `wait_before` or `may_send` panics in Rust, the events that are due come first. Points 21 and 22 of [decision 0093](../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md) say how the exception or panic reaches the program. If `MaySend` throws or `may_send` panics, the granted wait counts as abandoned. If `Ended` fails while the request is ending because of the limit, a cancellation, a failure after which it is not tried again, or a token that could not be renewed, that first cause counts, and the failure of `Ended` only goes to the log, by its type ([decision 0099](../docs/decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md) and [decision 0104](../docs/decisions/0104-rare-moments-of-a-storage-request.md)). What counts is what the reader has found before it calls `Ended`: after a failure that allows another try, it looks at the limit before that call, and at a cancellation only after it. So after such a failure, an exception of `Ended` goes before a cancellation. It counts also if the limit ends only while `Ended` runs. If `Ended` throws in .NET when it hears that a try was answered, the request ends with that exception, and the answer is not used. All this is for a request that the stream needs. If `Ended` fails for a token that several requests share, and there is no such first cause, the same points 21 and 22 hold: in .NET each request that waits for the token gets the same exception, and in Rust one of their streams passes the panic on and the others fail with "no token". A token that came with that fetch is not used, and the next request that needs one fetches it. What an exception of the strategy does to a request that the stream may not need is open ([#106](https://github.com/pcshrosbree/spruit/issues/106)). In Rust, the reader catches a panic of `ended` where a first cause counts, but a program built to abort on a panic ends in every case. What is tried again at all and the limit stay as this rule says.
    - *After the wait,* unless the request has ended meanwhile, the reader asks whether the try may go out ([decision 0090](../docs/decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md)). After a "no" it waits for 100 milliseconds ([decision 0099](../docs/decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md)). No strategy and no setting changes that. If the limit is over by the end of this pause, or the consumer cancels during it, the pause and the request end at once. Only if the request is still active does the reader ask again how long to wait. The reader has what the request needs before it asks, the token and the room in memory. If a token runs out or is refused during the wait and the reader cannot get a new one, the request fails without this question, and its wait counts as abandoned. After a "yes", the try waits for nothing that the strategy can hold back.
    - *For every wait that the strategy grants,* also one of no time, the reader tells it once how it ended: after the question whether the try may go out, if that was asked, and before the next question how long to wait for the same request. It does so as soon as the try has ended or been given up, and does not wait for the consumer to ask for an item. The try has *failed* if one of the failures came that stand above under "What is tried again", also if it is not tried again this time. It was *answered* if any other answer came. It was *abandoned* if the wait or the try was given up before its outcome was known: because the consumer cancelled, the stream ended for another reason, the limit was over, or the strategy said "no". That includes a granted wait that does not end before the limit.
    - *Each request has a number,* unique in the process and the same for all its tries. The strategy gets it with every question and every outcome. It also gets the wait that storage asked for with the last failure, as what is left of it, and none once it has passed. The time so far counts from the moment when the request's limit begins, or would begin if it had one, and goes on when a part that was fetched ahead becomes needed. For the fetch of a token, it counts from the start of that fetch. With an outcome, the strategy gets the same values as with the last question before it.
  - *Traces* ([decision 0107](../docs/decisions/0107-when-spruit-fetches-a-new-token-for-storage.md)). The reader sends storage no id and no state of the program's trace: none of the headers `traceparent`, `tracestate` and `Request-Id`. In .NET, it takes them off, since the library adds them. In Rust, it gives the library no tracer provider, and then the library adds none. Whether the id of a span of its own is sent later is open. If the program has set an application id or an id for the request (`x-ms-client-request-id`) for all of Azure's libraries, those still go there.
  - *A blob for which the listing gives no length, or the length 0.* The reader has asked then whether the entry is a folder (ITEM-23). If it is a blob, that answer also says what follows. Its `Content-Length` counts only if it has the digits 0 to 9 and nothing else, at least one and no more than 19, and is not above 9,223,372,036,854,775,807. Its ETag counts only in the form that counts in an answer to a request for a part (below).
    1. *Without a listed length,* the one of the answer counts, and from then on it is like a listed one. So the reader asks for no byte behind it, and an answer for a part has to name exactly the range that was asked for. The reader compares the ETag only if the length is 0, since otherwise the request for the first part shows a change. If the answer has no length that counts, somebody has to act.
    2. *With the length 0,* from the listing or from the answer, the reader asks for no part, so nothing else would show a change. If the answer has another ETag than the listing, the blob has changed (ITEM-22). If it has none that counts, somebody has to act. With the listed ETag, the blob is damaged, since no whole Capture blob is empty.
    3. *If the listing says 0, and the answer has the listed ETag and a length above 0,* the listing or the answer is wrong. The reader does not read the blob then, and somebody has to act.

    Where somebody has to act here, the error names no sequence number at which a new read can start.
  - *An answer that is not what was asked for* ([decision 0111](../docs/decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md) and [decision 0127](../docs/decisions/0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md)). This is about a request for a part of a blob, and not about one for a blob's properties. The reader checks an answer that says success in this order:
    1. *Another ETag than that of the listed version:* the blob has changed (ITEM-22), whatever else is wrong with the answer, but for an invalid `Content-Length` (below).
    2. *The answer is not what was asked for* if it has any other status of success than 206, such as 200 for a whole blob, or 203 from a proxy that has changed the answer, since changed bytes can be wrong events; has the header `x-ms-structured-body`, since Spruit never asks for bytes in a frame, and those of the frame are not the blob's; has no ETag; names another range, or none, or another length of the whole blob; or brings more bytes than it names. A range that is shorter because the blob ends there is right.
    3. *Fewer bytes than the right range that it names:* it has broken off, and the rules above hold.

    The ETag of an answer counts only if its header is there once and holds one pair of quotes, with nothing before or behind it. Between the quotes stand only characters that a listed ETag may have, and at least one. Any other counts as none. So does a weak one, such as `W/"0x8D"`, as an exception to decision 0111, point 3: a proxy can make an ETag weak while the blob stays the same.

    The reader goes by the range that the answer names and by the bytes that come. It does not compare the header `Content-Length` with the range. But if the answer has no `Transfer-Encoding`, and its `Content-Length` is empty, has anything but digits, has more than 19 digits, or is above 9,223,372,036,854,775,807, the answer counts as one that broke off before its first byte. That goes first, whatever the answer's status and its ETag are. So it is the other exception to decision 0111, point 3: such an answer does not show that the blob has changed, and a refusal with such a length does not say what has happened to the blob. An answer that names no length of the whole blob, as in `bytes 0-3/*`, names no other one. In the header `Content-Range`, the unit can be written in small or capital letters, as in HTTP. Each number has only the digits 0 to 9 and counts by its value, so zeros before it change nothing. If a listing has given the blob's length, the reader asks for no byte behind it. Then the answer has to name exactly the range that was asked for.

    The last byte of a range counts only once the answer is over, since one more could follow. If all bytes have come and the end of the answer has not, the next try asks for the last one again. If the reader gives a try up, the bytes that it has taken by then stay, but for that last one. What comes later changes nothing, a byte too many included. The decoder gets no byte of a part before the request for it is over. So once the reader has found that an answer is wrong, none of its bytes count, and those of earlier tries stay. A byte too many shows that only when it comes: if the try is given up before, the bytes of that answer stay as said above. If the request has failed in the end, the decoder gets the bytes that count, and the events that are due from them still come out. When the reader then needs a byte that is missing, the stream ends with the error of that request. The reader makes no new request for the rest of the part, however long the program has taken over the events in between. A part that was fetched ahead, and of which the reader had needed no byte when its request failed, is asked for afresh, as said above.

    *An answer that is no success* can speak of the blob too. With the error code `BlobArchived`, it is in the archive tier, whatever the status is, but for two kinds: those after which there can be another try, and 401, which speaks of the token. With the status 412 and any other code, or none, the blob has changed. With the status 404, the blob has gone (ITEM-22) if the error code is `BlobNotFound`. After any other 404, somebody has to act. The request fails at once then, and the strategy hears that this try was answered.

    If an answer is not what was asked for, the request fails at once, without another try, and the strategy hears that this try was answered. The error's kind is *somebody has to act* (ITEM-22), and it names no sequence number at which a new read can start. No byte of that answer counts. Events whose bytes came with earlier answers still come out, and then the stream ends. Two older rules hold here too: for a part that was fetched ahead, the reader asks afresh when it needs the part, and a search for an offset passes over the blob (ITEM-19).
  - *A listing without an end* ([decision 0111](../docs/decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)). In these two cases the listing fails, the stream ends, and the error's kind is *somebody has to act*:
    - *The pages go round in a circle.* Each page but the last names a marker for the next one. If a marker comes again in the same listing, that is a circle, whatever the pages hold. The reader need not notice it at once, and can have read some pages again by then.
    - *The listing is too long:* it has more than 10,000,000 names of the partition's blobs, the numbers behind the `_` at the end of these names (ITEM-23) have more than 200,000,000 digits together, or the ETags of these blobs have more than 400,000,000 characters together ([decision 0130](../docs/decisions/0130-more-exact-rules-for-reading-files-from-storage.md)). A name counts each time that it comes, also for its digits and its ETag, before names that come twice are put together. An ETag counts without its pair of quotes, if it stands in one. No setting changes the three bounds.

    Pages without a blob of the partition are no failure. After each thousand of them in a row, an entry in the log says that the reader is still listing. The *limit* of this rule is the time for one page, and never for a whole listing. A read that ends when it has caught up has another time limit, for its whole listing (ITEM-21), and its length is open ([#28](https://github.com/pcshrosbree/spruit/issues/28)).
  - *What follows when the limit is over.* The request has failed. If the stream needs a part of a blob, ITEM-22 decides. If it needs a page of a listing, it ends with the error of a failed request, after the events that are due, and a listing with a missing page never counts as a whole one. If only a check by choice (ITEM-18) needed the answer, the stream goes on. The error says how long and how often the reader tried.
  - *What counts if things come together* ([decision 0093](../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md) and [decision 0099](../docs/decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md)). An answer that has arrived whole counts, if the reader has not yet acted on the end of the limit or on a cancellation. So one that comes a moment after the limit can still count. If the consumer cancels before an error of the request has come out, the cancellation counts. That holds for the end of the limit, for a wait that does not end before it, if the strategy refuses the request or gives up, for a failure after which there is no other try, and for a token that cannot be renewed. It does not hold for an exception of the strategy: if a request that the stream needs has ended with one, that is what the consumer gets ([decision 0104](../docs/decisions/0104-rare-moments-of-a-storage-request.md)). If the limit ends or the consumer cancels while `WaitBefore` or `MaySend` runs, and that call then throws, the exception counts too. If only the limit ends, and `WaitBefore` then gives up, the error says that the strategy refused the request or gave up. For an exception of `Ended`, see above. If a try has failed in a way after which there is no other, and the reader sees that before it acts on the end of the limit, the error says how the try failed. In Rust, the same holds for a panic, but nothing comes out once the stream has been dropped.
    - *If the strategy is still running when a limit ends, and its call is about a token that several requests share,* the languages differ. In .NET, each request whose limit ends or whose consumer cancels meanwhile waits until the call returns, and the rules above hold for it. In Rust, a request ends at its limit, as long as the program's runtime has another thread free, and the error says that the limit was over, also if the strategy then refuses or gives up. If the call panics later, one of the streams that still wait passes the panic on. If none does, the program does not hear of it. And if a token has come, and all requests leave while `Ended` still runs, .NET keeps the token, and Rust drops it.
  - *Another time that ends first,* such as the answer time (ITEM-18), has the outcome that its own rule gives it.
  - *Cancelling* ends a wait for storage at once. If all bytes of the block that the reader is working on are there, those of an answer that still counts included, all its events that are due still come out, with any gap item before them, and a fault in it is reported ([decision 0104](../docs/decisions/0104-rare-moments-of-a-storage-request.md)). The reader looks at the cancellation before it begins a block, and begins no other one, even if its bytes are there. If bytes of the block are missing, the stream ends with the cancellation at once. But if they are missing because an exception of the strategy has ended the request for them, that exception comes out, and not the cancellation. In Rust, nothing comes out once the stream has been dropped.
  - *A warning* goes to the log once a partition's requests have been in trouble for 30 seconds. Trouble begins with a failed try: a strategy that only holds a request back is none, and neither is a token that has not come yet. An entry follows when all of them work again. If the stream ends first, there is no such entry.

  The cases in [`testdata/retry/`](../testdata/retry/README.md) show these points for one request, and for a fetch of a new token that begins while an old one is valid, with the second fetch that can follow it. They also show when the reader looks for a token before a try. They leave out a token that several requests share, the pause before the next attempt, what goes to storage in the headers, the pages of a listing, a part that is fetched ahead, the default strategy's waits, the warning, and what the stream does once a request has failed. The cases in [`testdata/answers/`](../testdata/answers/README.md) show how the reader takes the wait, the error code and the id from the headers, which pages of a listing it can read, and what an answer to a request for a part of a blob means.

### The connection to the hub

- **ITEM-25. When the connection to the hub breaks** ([decision 0110](../docs/decisions/0110-when-a-live-reads-connection-to-the-hub-breaks.md)). This is for a stream that reads live. The *limit* is a setting of the hub, apart from the one for storage: five minutes by default, another time, or none. Waiting for the next event on an open receiver is no failure, and has no limit. That includes the wait for the hub's answer after `files-stalled` (ITEM-18): the limit is about opening the receiver for it.
  - *Where the reader goes on.* It opens a receiver at the reference, inclusive, and checks that the hub returns the reference ([invariant 4](../docs/design/invariants.md)). If the hub does, the stream shows nothing of the break. If not, "A lost place" or "A mismatch" in ITEM-18 decides. If the hub refuses the place, as one does that has not reached that sequence number, it holds neither the reference nor a later event: "A lost place" applies at once. The reader does not wait for the hub then, and does not ask for that place again. Before the first event, the points at the end of this rule hold.
  - *The limit* runs while the stream needs the hub and has no open receiver. The strategy's waits and the fetch of a token are in it, before the first try too. When it is over, or if the strategy gives up before, the stream ends with an error that says how long and how often the reader tried.
  - *Repaired.* The connection is repaired when an event has come that the program has not had, or when the receiver has stayed open for 30 seconds. Then the next break has the full limit again. If the receiver breaks before that, the old time goes on from where it stood.
  - *One try* to open has 30 seconds, from the look-up of the name to the open receiver. The reader has a valid token before the try goes out. If the hub asks for another one in its middle, the 30 seconds stand still while the reader waits for the credential.
  - *A connection that brings no byte for two minutes* counts as broken. The reader asks the hub for signs of life, and a quiet hub sends them too.
  - *An old connection* is one that broke, one on which a link fell silent (ITEM-18), or one on which a try to open ran out of time. No new receiver uses it. Other receivers on it stay, and the reader closes it when the last one has gone. A connection on which the hub refuses an opening is not old because of that. One that is old already stays old.
  - *These failures end the stream at once:* another reader has taken over the partition; the hub refuses the right, or at an opening a token that the reader has just fetched; the hub, the partition or the consumer group does not exist; or the hub's answer breaks the protocol or one of the reader's limits. If another reader has taken over, a run with a coordinator first asks whether the assignment, with this partition in it, is still its own ([decision 0058](../docs/decisions/0058-a-run-and-how-it-saves-stops-and-fails.md), points 18 to 20). If it is not, that assignment ends and the run goes on. If it is, or if the coordinator does not answer, the stream ends with the error.
  - *After every other failure the reader tries again.* The exception is a place that the hub has refused. No token, and a name that is not found, are tried again only once each has worked for the live hub. These are the failures, with the names under which a strategy and the log have them:

    | Failure | When |
    | --- | --- |
    | `no_connection`, `host_not_found`, `no_token` | As for storage (ITEM-24) |
    | `no_answer` | The 30 seconds of a try are over, or those of the shared connection that it waits for. Or a receiver fell silent ("A lost place" in ITEM-18) before the connection was repaired |
    | `broken_off` | A receiver that was open has ended before the repair, for none of the reasons below: without a reason or with a general one, because the token has run out, or because no byte came for two minutes |
    | `busy` | The hub says that it is busy |
    | `server_error` | The hub reports a fault of its own |
    | `too_many_readers` | The consumer group has as many readers of this partition as it may |
    | `unknown` | The hub gives a reason that the reader does not know, or none at an opening |

  - *A check by choice* (ITEM-18) never ends the stream by a failure in it.
  - *The files help out* in a read that may use both origins. *Trouble* begins with a break, or with the first try at the start, and ends when the connection is repaired. If there has been trouble for 30 seconds, no receiver is open, and the files hold the reference and a later event, the reader goes on in the files. A mode change says so (`live-unavailable`, ITEM-12), but not before the stream's first event (ITEM-13). The switch itself brings no gap item, and all other rules for the files hold. If a receiver is open when the 30 seconds are over, the reader waits: either the connection is repaired, or the receiver breaks, and then it switches at once. If the files come that far only later, it switches then.
    - While the stream reads files, the limit does not run, also while it waits at their end for the next blob. The ordinary rules say when it goes back to the hub. It *needs* the hub again only if no new blob has come for the silence time of the files (ITEM-12), and then has the full limit again. Here that silence is enough, also if the hub has named no later event. A partition on which nothing happens counts too, since the reader cannot tell the two apart while the hub is away.
    - If the files do not hold the reference, the reader goes on trying the hub until the limit is over. It does not go on in the files with a gap item. After a silent link that is different ("A lost place" in ITEM-18), since the hub had its chance to answer there.
  - *The hub's token.* The reader renews it five minutes before it runs out. An attempt has 30 seconds to fetch the new token and hand it to the hub. After one that brought nothing, the next begins 30 seconds later. A token that runs out no later than the old one is none. Meanwhile the stream goes on, also if the hub refuses the new token, and also after the old one has run out, for as long as the hub keeps the receiver open. If the hub ends it after that, it is a break, whatever reason the hub gives, unless another reader has taken over.
  - *The strategy* for the hub hears one request, of the kind `open_receiver`, each time the stream needs a receiver: at the start, after a break, after a silent link, on the way back from the files, or for a check by choice. The request ends when the connection is repaired, the stream ends, the check is given up, or the files take over. It begins without a failed try, so a break after a repair is none. The elapsed time and the time left stand still while a receiver is open. The default strategy is that of ITEM-24. What ITEM-24 says of the questions to a strategy, of its answers and of the pause after a "no" holds here too. The hub speaks no HTTP, so there is neither a status nor a wait that it asked for.
    - For each wait that the strategy has granted, the reader calls `Ended` exactly once and says how it ended. It was *answered* if the connection is repaired, if the hub refuses the place, or if the hub gives an answer that ends the stream or the assignment, also while a receiver is open. It has *failed* if the receiver did not open for any other reason, or if it broke or fell silent before the repair. That is so too if the hub asks for a token in the middle of the try and none comes, and if a name or a token has never worked, although this ends the stream. It was *abandoned* if the outcome is not known yet when the consumer cancels, the limit is over, the check is given up or the files take over; if the strategy says "no"; and if the token runs out during the wait and no new one comes.
    - If `Ended` throws, points 3 to 5 of [decision 0104](../docs/decisions/0104-rare-moments-of-a-storage-request.md) hold here too. After *answered*, the stream ends with that exception. Events that came before still come out. The event with which the connection was repaired does not: it comes after a restart.
    - The reader has a valid token before it asks the strategy about an opening. A token that the hub asks for in the middle of a try belongs to that try, and the strategy is not asked about it.
    - Renewing the token in time is one attempt and one pause for the whole hub. Each attempt is a request of its own with one try, of the kind `get_token`. If the strategy gives up, asks for a wait, or says "no", that attempt falls away, and the next is due 30 seconds later. An opening uses every token that has not run out. If it needs a new one while an attempt is under way, it joins. From then on the attempt is not cut off after 30 seconds, and if it fails, that is the first failed try of the request for the token. A pause does not hold such an opening back.
  - *Streams that share a connection* each make their own tries. The first whose strategy says yes begins to make the connection, and others that have their yes meanwhile join. Making it has 30 seconds of its own from its start, for name, TCP and encryption. If it fails, each stream that waits for it has a failed try. It goes on as long as one of them needs it. How the opening of a receiver ends is a matter of its own stream alone, and no other stream's try has failed because of it. A stream whose strategy has not said yes is not touched: its wait goes on. Each stream keeps its own limit.
  - *A start at the newest event* needs the hub's answer which event that is, by the ways of asking that the reader has ([decision 0077](../docs/decisions/0077-how-the-reader-asks-the-hub.md)). If it does not come within the answer time, the stream ends with an error that says so, and why. That holds whether a run keeps progress or not. A files-only read takes the end of the files, as before.
  - *A break before the first event.* The reader goes on as a restart from the checkpoint of that moment would (ITEM-19, "A checkpoint from before the first event"), so the place of the start does not move. If the hub has removed the event behind which or at which the stream began, "A lost place" applies, and says whether there is a gap item. If the reader had not found such an event yet, as with a start at the earliest event before anything has come, it makes the start again, and there is no gap item. *One exception:* after a start at the newest event, if the hub still names the same event as its newest, nothing has come since, and there is no gap item, also if the event itself has been removed.
  - *A warning* (`hub.unavailable`) goes to the log once a partition has had trouble for 30 seconds and no receiver is open. An entry (`hub.recovered`) follows when the connection is repaired. Without the warning, there is no such entry. If a token cannot be renewed, one warning says so (`hub.token_not_renewed`), until it works.
  - *Open:* a connection that lives and brings no event, on a hub without Capture ([#40](https://github.com/pcshrosbree/spruit/issues/40)); how the failures of a proxy count; where the reader opens next if the hub has refused its place and the files hold no later event, and how it goes on in a hub whose numbers have begun anew; what follows if only the offset differs after a break ("A probable match" in ITEM-18); and how often the reader lists the files while the hub is away ([#28](https://github.com/pcshrosbree/spruit/issues/28)).

  No shared case shows this rule yet.

### The hub's answer over HTTPS

- **ITEM-26. The hub's answer over HTTPS to the question how far a partition goes** ([decision 0077](../docs/decisions/0077-how-the-reader-asks-the-hub.md), point 7). The question names a hub, a consumer group and a partition. The answer is an XML document in [the form that Microsoft shows](https://learn.microsoft.com/rest/api/eventhub/get-partition-runtime-metadata). It gives the oldest and the newest sequence number and the newest event's offset and enqueued time, or it says that the partition never had an event, or it is not valid. This rule is about an answer with the status 200.
  - *What counts in it.* The outermost element is `entry`, and right in it stand `id`, `title` and `content`, all in the XML namespace `http://www.w3.org/2005/Atom`. Right in `content` stands `PartitionDescription`, and right in that `BeginSequenceNumber`, `EndSequenceNumber`, `LastEnqueuedOffset` and `LastEnqueuedTimeUtc`, all in `http://schemas.microsoft.com/netservices/2010/10/servicebus/connect`. Each counts only in that place and in that namespace, whatever prefix it has. Attributes do not count. The `id`, the title and the four elements in `PartitionDescription` hold the *values*. The answer is not valid if one of these six is missing, except the title, or if one is there twice or has another element in it. It is not valid either if there are two `content` in the entry, or two `PartitionDescription` in a `content`, also if one of them is empty. The order does not matter, and the reader passes over every other element, also the three on size and rates that Microsoft's page lists too.
  - *The XML* has to be well-formed and in UTF-8 to its last byte, with or without a byte order mark. If its declaration names another encoding, or another version of XML than 1.0, the answer is not valid. A comment in a value is no part of it, and characters written in one of XML's other ways count as themselves. Spaces in a value are part of it. So a number, the time or a title with a space in it is not valid, and an offset keeps its spaces. A document type makes the answer not valid, so there are no entities but those of XML itself. Two rare kinds of XML are left to each implementation, which may take or refuse them: an attribute `xml:space` with another value than `default` or `preserve`, and a name with a character that only newer editions of XML 1.0 allow there.
  - *Is it the answer to this question?* The reader takes the `id` as a text and leaves no part of it to a parser for addresses. It has to have the form `scheme://host/hub/consumergroups/group/partitions/partition`, and behind that nothing, or a `?` and any text. No part of it is empty or has a `/`, `?` or `#` in it, and the scheme has no `:`. Nothing else about the scheme and the host counts. Which namespace has answered is shown by the connection and not by the `id`: a namespace can have an alias, and then the host there need not be the one that was asked. `consumergroups` and `partitions` are written exactly so.
    - The hub, the group and the partition have to be those of the question. The reader first cuts off the first `?` and all behind it. Then it divides the text at each `/`, and then it undoes percent-encoding once in each of the three names, as UTF-8. A `%` that no two hexadecimal digits follow stays as it is. If the bytes are not UTF-8, the name is another one.
    - In the hub and the group, A to Z count as a to z, so that another spelling does no harm. Every other character counts as it is. The partition has to be the same text.
    - If the `id` has another form, or one of the three names differs, the answer is not valid. A title that is not the partition, as the same text, makes it not valid too. Microsoft's page shows the `id` and the title in this form in its example, and does not promise it.
  - *A sequence number* is written in the digits 0 to 9, with a minus sign before them if it is negative, so `-0` is not valid. It fits into a signed 64-bit integer. Zeros in front change nothing.
  - *The time* has the form `2026-12-17T09:00:42.294Z`, in the years 1 to 9999: each number has as many digits as here, the date is valid by the rules of the Gregorian calendar, for every one of these years, the hours go to 23, and the minutes and seconds to 59. It can have fewer digits after the second, or none, and then no point either. It can have further digits only if they are zeros. So the reader never rounds it. Microsoft's page shows three digits, and does not say whether there can be fewer or more.
  - *Never had an event:* both sequence numbers are −1, the offset is `-1`, and the time is the first moment of the year 1. All four have to be so. Microsoft's page does not describe these values. They rest on [our runs](../spikes/results/hub-run.md#a-partitions-range-over-amqp) alone, so the hub can change them. Our page on them names the year 1 for the time, and not the moment. If the hub changes some of them, the answer is not valid. If it changes all four, to values that an event could have, the reader cannot tell.
  - *The offset* is a text. The reader hands it on as it is, and reads nothing out of it (EVENT-5).
  - *An answer about an event:* the oldest number is not negative and not greater than the newest, the offset is not empty and not `-1`, and the time is not that first moment. Anything else, such as a mixture of the two, is not valid. A valid answer does not show that the event can still be read (0077).

  The cases in [`testdata/hub-answers/`](../testdata/hub-answers/README.md) show these points. They leave out the limit on the answer's size, which decision 0077 asks for and each library sets for itself, other statuses, and what the reader does without a valid answer (0077, points 4 to 6).

## Canonical form

Golden data needs one form of an item stream that both implementations can be compared
against. The two hold their events in memory in different ways
([decision 0036](../docs/decisions/0036-who-owns-an-events-memory.md)), so the comparison is on
this form, not on either language's types.

### Lines

- **One JSON object per line** ([JSON Lines](https://jsonlines.org/)), in the order the stream
  yields the items. An event batch is written as one line per event (ITEM-3).
- **Each line has exactly one key,** the kind, and its value is an object:

  | Kind | Keys, each always present |
  | --- | --- |
  | `event` | `seq` (integer), `enqueued` (time), `merge_time` (time), `origin` (`files` or `live`); [the event model](event-model.md#canonical-form) adds the rest |
  | `watermark` | `time` (time) |
  | `mode_change` | `from`, `to` (origins), `reason` (string), `reference` (integer) |
  | `gap` | `last_known`, `next_found` (each a bound or `null`), `reason` (string), `requested` (integer or `null`). With the reason `event-unreadable`, and only then, also `unreadable_event` (a bound, always with its enqueued time) |
  | `end` | `error` (string or `null`): the last line of a stream that ended with an error, or normally (`null`); not an item |

  A bound is `{"seq": <integer>, "enqueued": <time or null>}`. Its enqueued time is `null` only
  for a reference with none (ITEM-19, open). The names of the errors are in ITEM-22; those that it does not name are open (#27). A stream that ends with a cancellation has no `end` line.
- **Merge time.** `enqueued` is the event's own enqueued time and `merge_time` its merge time
  (decision 0026, point 7). A golden case that starts mid-partition states the seed of the
  running maximum in its input: for a fresh start, or a resume from before the first event, none, so the maximum starts at the first
  admitted event's enqueued time; for any other resume, the checkpoint with its merge time; for a
  checkpoint written before decision 0026, its enqueued time; for one imported without either
  time, none, so the maximum starts at the first event admitted after the resume (point 4; that
  resume's continuity check is #31's).
- **Origin.** The `origin` key is that of decision 0019, point 4. It is the
  item's record of where the event was read from, not one of the event's own fields that
  [invariant 8](../docs/design/invariants.md) requires to be the same from both origins.
- **Times** are strings in UTC with exactly three fractional digits:
  `2026-12-17T22:21:14.123Z`. Where a time comes from, and its precision, is the event model's
  ([EVENT-4](event-model.md#fields)); a time in any other form is invalid here.
- **Sequence numbers** are JSON integers, written with no fraction or exponent, in the range of a
  signed 64-bit integer. A reader of the form parses them as signed 64-bit integers, never
  through a floating-point number. The golden data of #19 is to include 9007199254740993, which a
  floating-point parser reads as 9007199254740992.
- **Keys** are `snake_case`, apart from the names of an event's own properties, annotations and fields
  ([the event model](event-model.md#canonical-form)). A line with a repeated key is invalid. **Reasons** are `kebab-case`
  strings; each language maps a reason to its own enumeration case by name. The lists of reasons
  may grow, so a consumer handles a reason it does not know, but an expected output holds only
  reasons this page defines.

### Comparison

- **Two streams are compared on their lines:** the events in order, and the mode changes, gap
  items and `end` line in their places among the events. Two lines are the same when they parse
  to the same values; key order and white space do not matter.
- **What the lines leave out is checked apart,** on each implementation's own stream: that no
  batch is empty and none mixes origins (ITEM-2, ITEM-4), and the watermarks. While ITEM-8 is
  open, a test asserts that the stream yields no watermark item at all. After that, the tests
  check each watermark against ITEM-5 and ITEM-6. Expected outputs never hold watermark lines,
  and the actual stream's watermark lines are dropped before the comparison: a watermark beyond
  the last event follows from what the reader saw at some wall-clock time, so neither its place
  nor its value is golden.
- **Golden inputs** (#19) will hold what the reader's choices depend on, such as listings, hub
  answers and the passing of configured times, so that where a mode change or a gap item falls
  is fixed by the input.

### Examples

**Capture that has stalled.** Capture stalls after event 41, and the reader switches to live. The hub no longer holds the
reference. The events are shown without the keys that the event model adds:

```jsonl
{"event": {"seq": 41, "enqueued": "2026-12-17T22:21:14.123Z", "merge_time": "2026-12-17T22:21:14.123Z", "origin": "files"}}
{"mode_change": {"from": "files", "to": "live", "reason": "files-stalled", "reference": 41}}
{"gap": {"last_known": {"seq": 41, "enqueued": "2026-12-17T22:21:14.123Z"}, "next_found": {"seq": 598, "enqueued": "2026-12-18T00:14:44.334Z"}, "reason": "live-position-missing", "requested": null}}
{"event": {"seq": 598, "enqueued": "2026-12-18T00:14:44.334Z", "merge_time": "2026-12-18T00:14:44.334Z", "origin": "live"}}
```

**Capture that was switched on late** ([decision 0054](../docs/decisions/0054-a-chosen-switch-needs-the-position-in-both-sources.md)). The hub
holds the partition's events from 100, and the first Capture blob holds 103 and 104. The program starts
at the earliest event and is slow, so the reader is far behind when it has yielded 100. It checks
the files, which do not hold 100. So it stays live, and the stream shows nothing. It checks again
when it has yielded 103, the first event that the check found. It is still far behind, and the files also hold 104, so the check passes:

```jsonl
{"event": {"seq": 100, "enqueued": "2026-12-17T09:00:00.000Z", "merge_time": "2026-12-17T09:00:00.000Z", "origin": "live"}}
{"event": {"seq": 101, "enqueued": "2026-12-17T09:10:00.000Z", "merge_time": "2026-12-17T09:10:00.000Z", "origin": "live"}}
{"event": {"seq": 102, "enqueued": "2026-12-17T09:20:00.000Z", "merge_time": "2026-12-17T09:20:00.000Z", "origin": "live"}}
{"event": {"seq": 103, "enqueued": "2026-12-17T09:30:00.000Z", "merge_time": "2026-12-17T09:30:00.000Z", "origin": "live"}}
{"mode_change": {"from": "live", "to": "files", "reason": "fell-behind", "reference": 103}}
{"event": {"seq": 104, "enqueued": "2026-12-17T09:40:00.000Z", "merge_time": "2026-12-17T09:40:00.000Z", "origin": "files"}}
```

**A lost place** ([decision 0057](../docs/decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md)). The reader is live and slow. The hub removes everything below 300, and the
first Capture blob begins with 500. Neither holds the reference, 200. The hub's 300 is the earliest later event, so the reader stays live:

```jsonl
{"event": {"seq": 200, "enqueued": "2026-12-17T09:00:00.000Z", "merge_time": "2026-12-17T09:00:00.000Z", "origin": "live"}}
{"gap": {"last_known": {"seq": 200, "enqueued": "2026-12-17T09:00:00.000Z"}, "next_found": {"seq": 300, "enqueued": "2026-12-17T10:00:00.000Z"}, "reason": "live-position-missing", "requested": null}}
{"event": {"seq": 300, "enqueued": "2026-12-17T10:00:00.000Z", "merge_time": "2026-12-17T10:00:00.000Z", "origin": "live"}}
```

If the first blob begins with 250 instead, the reader goes on there:

```jsonl
{"event": {"seq": 200, "enqueued": "2026-12-17T09:00:00.000Z", "merge_time": "2026-12-17T09:00:00.000Z", "origin": "live"}}
{"mode_change": {"from": "live", "to": "files", "reason": "live-position-expired", "reference": 200}}
{"gap": {"last_known": {"seq": 200, "enqueued": "2026-12-17T09:00:00.000Z"}, "next_found": {"seq": 250, "enqueued": "2026-12-17T09:30:00.000Z"}, "reason": "files-position-missing", "requested": null}}
{"event": {"seq": 250, "enqueued": "2026-12-17T09:30:00.000Z", "merge_time": "2026-12-17T09:30:00.000Z", "origin": "files"}}
```

If the link stalls after 200 while the hub still holds 200 and 201, and the first blob begins with 500, a new receiver returns 200 and then 201. The stream shows only the events:

```jsonl
{"event": {"seq": 200, "enqueued": "2026-12-17T09:00:00.000Z", "merge_time": "2026-12-17T09:00:00.000Z", "origin": "live"}}
{"event": {"seq": 201, "enqueued": "2026-12-17T09:00:05.000Z", "merge_time": "2026-12-17T09:00:05.000Z", "origin": "live"}}
```

**A mismatch** ([decision 0062](../docs/decisions/0062-another-event-under-the-same-number.md)). The reader is live and far behind when it has yielded 200. It checks
the files, which hold another event under 200. The hub still holds the reader's own, so it stays live. It already has 201 in hand. No second `position-mismatch` item follows for this disagreement:

```jsonl
{"event": {"seq": 200, "enqueued": "2026-12-17T09:00:00.000Z", "merge_time": "2026-12-17T09:00:00.000Z", "origin": "live"}}
{"gap": {"last_known": {"seq": 200, "enqueued": "2026-12-17T09:00:00.000Z"}, "next_found": {"seq": 201, "enqueued": "2026-12-17T09:00:05.000Z"}, "reason": "position-mismatch", "requested": null}}
{"event": {"seq": 201, "enqueued": "2026-12-17T09:00:05.000Z", "merge_time": "2026-12-17T09:00:05.000Z", "origin": "live"}}
```

If a reader resumes after 200, the hub holds another event under 200, and the first Capture blob begins with 500, no origin holds the reference. The stream ends:

```jsonl
{"gap": {"last_known": {"seq": 200, "enqueued": "2026-12-17T09:00:00.000Z"}, "next_found": null, "reason": "position-mismatch", "requested": null}}
{"end": {"error": "position-mismatch"}}
```

All these examples are cases that the golden data (#19) has to hold.
