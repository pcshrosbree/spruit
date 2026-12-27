# The merge rules

> *A partition group merges the streams of its partitions into one stream. The merge orders
> events by merge time, then source id, then sequence number, and releases an event only when no
> source in the group can still deliver one with a smaller key. Watermarks decide when an event
> is released, never the order, so a replay from the same checkpoints, with their merge times,
> over the same events gives the same order of events as the first run. A group that carries on
> through a stall is the exception: it passes over a quiet source, and orders by a release time that
> can be later than the merge time. This page states those rules so that the .NET and Rust merges
> release the same events in the same order. Rules marked open name the issue that settles them.*

> **Status:** specified, with open points
> ([#61](https://github.com/pcshrosbree/spruit/issues/61)). No implementation exists yet. The
> merge is stage 4 of the [roadmap](../ROADMAP.md); its rules are written now so that stage 3's
> stream items leave room for them.

The design behind these rules is in [Partition groups and merge](../docs/design/groups-and-merge.md).
The items each partition yields are in [Stream items](stream-items.md).

## Terms

- **Source:** one partition source of the group ([invariant 1](../docs/design/invariants.md))
  and the item stream it yields.
- **Received:** an item the merge has taken from a source's stream, in that stream's order. A
  received event is *held* until the merge releases it or, when the stream ends, gives it up
  (MERGE-17). The merge may read ahead of what it
  releases, within a bounded budget ([invariant 13](../docs/design/invariants.md)); the budget
  is [#31](https://github.com/pcshrosbree/spruit/issues/31)'s.
- **Released:** an event the merged stream has yielded to the consumer.
- **Checkpoint:** one entry for each source. An entry after a released event has its sequence
  number, offset and enqueued time
  ([decision 0017](../docs/decisions/0017-checkpoints-per-partition-committed-per-group.md)) and
  its merge time ([decision 0026](../docs/decisions/0026-merge-time-is-a-running-maximum.md),
  point 3), committed for the whole group at once. It may lag the last released event, never
  lead it: it never passes an event still held, since a restart would then lose that. An entry *at* a held event does not pass it
  ([invariant 14](../docs/design/invariants.md)). The merge uses its merge time as the seed
  of MERGE-3, or, for a checkpoint without one, what MERGE-4 says. A source of which no run has
  released an event yet has an entry from before its first event ([ITEM-19](stream-items.md#starts-and-resumes),
  [decision 0066](../docs/decisions/0066-a-checkpoint-can-hold-a-start.md)). An entry that names an event stays until a run releases
  an event of that source.

## Merge time

- **MERGE-1. The merge key** of an event is its merge time, then the id of its source, then its
  sequence number ([invariant 11](../docs/design/invariants.md)). In a group that carries on, the
  release time takes the merge time's place (MERGE-20). Two events of one group never
  share a key: within a source, sequence numbers differ. This page states the rules for Event
  Hubs sources. [Decision 0013](../docs/decisions/0013-mixed-broker-groups-through-connectors.md)
  lets a source of another connector supply its own merge time, which never goes backwards, and
  its own ordered position in place of the sequence number.
- **MERGE-2. The merge time of an Event Hubs event is a running maximum** of the partition's
  enqueued times, in milliseconds (decision 0026):
  `merge_time(e[i]) = max(merge_time(e[i-1]), enqueued_time(e[i]))`, over the events the
  partition's stream admits, in sequence-number order. The maximum includes the event's own
  enqueued time. It never goes backwards within a partition, as decision 0013 requires. On a
  fresh run whose enqueued times never go backwards it equals the enqueued time, and the order
  of events is unchanged. Only events count: a watermark never raises the running maximum.
- **MERGE-3. Where the running maximum starts.** On a fresh run, the first event's merge time
  is its own enqueued time. On a resume, `merge_time(e[-1])` is the checkpoint's merge time
  (decision 0026, point 3), so the first event admitted after the resume gets the later of that
  and its own enqueued time, and a resumed run's merge times can stay above its enqueued times
  for a while. The maximum runs unbroken to the run's end, across mode changes and gap items.
  The same events read from the same checkpoints, with their merge times, therefore always get
  the same merge times. A run from another start position, or one in which a gap item stands
  for events another run read, can reach a different maximum.
- **MERGE-4. A checkpoint without a merge time,** for a released event, seeds the maximum as decision 0026, point 4,
  says: from its enqueued time if it has one, otherwise from the first event admitted after the
  resume. How a resume from an event whose checkpoint has no enqueued time meets invariant 4's check is open
  ([#31](https://github.com/pcshrosbree/spruit/issues/31), as decision 0026 says). A source with an
  entry from before its first event has no seed, even if the entry names an event: as on a fresh run, its first event's merge time is its own
  enqueued time. A source for which no entry is stored begins at the start that the program gives
  ([decision 0066](../docs/decisions/0066-a-checkpoint-can-hold-a-start.md)).
- **MERGE-5. The enqueued time must be the same from both origins,** to the millisecond, or the
  merge time depends on the origin (decision 0026, point 2). Decision 0019,
  point 2, takes it from `x-opt-enqueued-time`. Some published records of 2019 lack that field. What the
  reader does when the field is missing or cannot be used, or the origins disagree, is in
  [EVENT-4](event-model.md#fields).

## Source ids

- **MERGE-6. A source id is unique within a group, is not empty,** and stays the same across
  runs, since a replay's order depends on it. A group with no source, or with an empty or
  repeated id, is refused when it is configured. Each source of a group is a different partition: a group that names one
  partition twice, under any ids, would deliver its events twice, and is refused too, whether
  its ids are configured or derived. How an id is tied to its partition, and so how two ids
  for one partition are recognised, is open with MERGE-8.
- **MERGE-7. Source ids are printable ASCII and compare byte by byte.** Every byte
  of an id is between 0x21 (`!`) and 0x7E (`~`), so an id holds no space. Namespace, hub and
  partition names are ASCII already. A group whose ids break the rule is refused when it is
  configured. It makes ordinal comparison agree in both languages, and stops two Unicode
  spellings of one visible id from becoming two ids. Without it, .NET's `string.CompareOrdinal`
  compares UTF-16 code units and orders a character above U+FFFF before one between U+E000 and
  U+FFFF, the opposite of Rust's `str` order. The first byte that differs decides, and an id
  sorts before a longer one that begins with it. Byte order is text order: `…/10` sorts before
  `…/2`, and `a` before `a/0`.
- **MERGE-8 (open). The canonical form of an Event Hubs source id,** and whether the consumer
  names it in configuration or the connector derives it from namespace, hub and partition
  ([#31](https://github.com/pcshrosbree/spruit/issues/31),
  [#34](https://github.com/pcshrosbree/spruit/issues/34)). Decision 0019, point 13,
  leaves that to this rule. If it is derived, the parts that the service treats as
  case-insensitive are written in one case, so that two spellings of one hub give one id.

## Release

- **MERGE-9. Each source's own order is kept.** Every source yields its events in key order
  (MERGE-2 and [ITEM-1](stream-items.md#event-batches)), so the merge only interleaves them.
- **MERGE-10. A source's watermark** is the later of the last watermark item and the merge time
  of the last event the merge has received from it, taking its items in the order received,
  whether or not that event has been released. A source that has yielded neither has no
  watermark. The merge time in its checkpoint only seeds the running maximum (MERGE-3). It does not give the source a watermark. An event whose merge time equals a watermark its source has yielded is allowed. A
  watermark item that is earlier than the source's last event's merge time, but not earlier
  than any watermark item before it, is allowed and leaves the source's watermark unchanged; later watermark items are still
  compared with it under ITEM-6. A source that yields an event with a merge time before a watermark item it has
  already yielded has broken [ITEM-5](stream-items.md#watermarks), and one that yields a
  watermark item earlier than an earlier watermark item has broken ITEM-6. The merge applies
  ITEM-6 to watermark items only, not to the watermark that ITEM-7 lets a consumer infer from
  the last event. In either case the merge ends the merged stream with an error, and never
  releases an event that broke ITEM-5; what it yields before the error is MERGE-17's.
- **MERGE-11. The release rule,** under *wait* (MERGE-19). MERGE-20 says what differs in a group that
  carries on. Let *e* be source *s*'s earliest held event, with merge time *t*. The merge releases *e* when, for every other source *r* in the group, either:
  - *r* holds an event, and its earliest held event has a key greater than *e*'s; or
  - *r* holds none, and its watermark is later than *t*, or equal to *t* when *r*'s id sorts
    after *s*'s.

  A watermark equal to *t* still allows an event at that time from a source whose id sorts
  first, which is why the tie needs the second clause. A source whose stream has ended normally
  ([ITEM-21](stream-items.md#what-is-not-an-item), [decision 0064](../docs/decisions/0064-a-read-can-end-when-it-has-caught-up.md)) and that holds no event no longer counts as *r*. Only events are held; a mode change or
  gap item is never what a source "holds". In a group of one source, no other source can
  delay a release. The merge releases each event as it receives it, subject to the rules for the end of a stream in MERGE-17.

  The merge acts on what it has received in the order in which it received it, and before it releases another event ([decision 0103](../docs/decisions/0103-more-exact-rules-for-merging-partitions.md)). Only a *step* of MERGE-20 that has begun goes first.

  Whenever a request of the consumer would otherwise have to wait, every source whose stream has not ended and that holds no event can supply its next
  item, or its end, however much the merge has read ahead from the others. The read-ahead budget leaves room for that under both
  stall policies; its size is [#31](https://github.com/pcshrosbree/spruit/issues/31)'s. While the merge has something ready to yield, it need not ask such a source. So it can receive that source's error much later, with no fixed limit. What a step of MERGE-20 would yield is not ready before the merge has looked at the clock.
- **MERGE-12. Order does not depend on timing.** For given valid input streams, under the
  *wait* policy and with no source's stream ending with an error, whatever the order in which their items
  arrive, the merged stream releases the same events in the same order. Property tests that
  vary arrival timing and origin are planned to check this
  ([Testing strategy](../docs/design/testing-strategy.md#deterministic-merge)).
- **MERGE-13. An idle source holds the group back.** Until a partition source can advance its
  watermark without an event ([ITEM-8](stream-items.md#watermarks),
  [#31](https://github.com/pcshrosbree/spruit/issues/31)), it yields no watermark item, so its
  watermark is its last event's merge time, and it holds back every event whose key is greater
  than that allows. A partition that has yielded no event has no watermark at all, so under
  *wait* its group releases nothing. Until ITEM-8 is settled, *wait* therefore cannot serve a
  group with an unused partition, unless that partition's stream ends normally (MERGE-11). The golden cases below give some sources watermark items,
  which a partition reader does not yet yield, to test the release rule's second clause.

## Items of the merged stream

- **MERGE-14. Events.** The merged stream yields events in the order MERGE-11, or MERGE-20 in a group that
  carries on, releases them.
  A merged batch can hold events of several sources and of both origins. Each event carries the
  id of its source and its origin flag. Both origins in one batch and the origin flag are
  decision 0019's, point 4.
- **MERGE-15. The group's watermark** is the earliest, over the sources, of the merge time of
  the source's earliest held event if it holds one, otherwise the source's watermark
  (MERGE-10). While any source has neither, the group has no watermark. A source that has ended normally
  and holds no event does not count. A watermark item W is
  yielded only after every event with a merge time before W has been released, and each one is
  later than the one before it; the merge need not yield every advance. Until ITEM-8 is settled
  the merged stream yields no watermark item, since no source can promise more than its events
  do. In a group that carries on, MERGE-20 says which sources count, and in which time. What the group's watermark is
  if no source counts any more is open with ITEM-8 ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **MERGE-16. Mode changes and gap items** of a source pass into the merged stream with the
  source's id. Their place is fixed by their own source's events, not by time. These rules hold
  while the merge goes on; MERGE-17 says what becomes of a waiting item when the stream ends.
  - The merge never moves an item across an event of its own source, so a source's items keep
    their place in its stream.
  - Items that come before a source's first event are yielded as soon as they are received, and before any further event is released.
  - An item that comes after an event *e* of its source is yielded once *e* has been released
    and the item has been received, and before any further event is released ([decision 0103](../docs/decisions/0103-more-exact-rules-for-merging-partitions.md)). The one exception, here and in the point above, is a step of MERGE-20 that has begun. When the merge releases *e*, it yields at once, in their
    source's order, the mode changes and gap items it has already received that follow *e*
    before that source's next event, and only then releases any further event. It does not wait
    for items it has not yet received.
  - Under *wait*, when no watermark item stands between *e* and the item, no event is released
    between them. If the merge had received the item before releasing *e*, the flush above
    yields it first. If not, the merge has received no event or watermark item after *e* from
    that source (other mode changes and gap items may have come first, and raise nothing), so
    the source holds no event and its watermark is *e*'s merge time. Mode changes and gap items
    that arrive before the item raise nothing either, and the source yields no event or watermark
    item before the item, so no event with a greater key can be released first. Before a
    source's first event the same holds, since a source with no watermark holds the whole group
    back (MERGE-13). Such an item's place among the events is therefore the same on every replay
    of the same item streams.
  - Two things depend on timing: the order across sources of items that stand between the same
    two events, and an item's place among other sources' events when a watermark item stands
    before it or the group carries on.
  - A gap item's place says nothing about time. Enqueued times can go backwards, so another
    source's event can be released before a gap item although its enqueued time falls between
    the gap's bounds. For example, source A yields events enqueued at 30 and then 10, both with
    merge time 30, then a gap item whose bounds were enqueued at 10 and 40. Source B's event at
    20 is released before both of A's events, and so before the gap item.
  - If the event before an item is held because another source is idle under *wait*, the item
    waits behind it, as does every later event of its source, so no event after a waiting gap
    item is released before it. This holds for a gap item as for a mode change
    ([decision 0031](../docs/decisions/0031-a-gap-item-waits-in-its-place.md)): the consumer does not
    receive the gap item until the event before it is released, and while the other source stays
    idle, that wait has no limit.
    Telemetry counts and logs the gap when the partition's own stream yields it
    ([Telemetry](../docs/design/telemetry.md#a-gap-that-a-merge-holds-back)).
  - A gap item with no upper bound follows the same rules. That the partition stream yields it
    without waiting for a later event ([ITEM-17](stream-items.md#gap-items)) is decision
    0019's, point 15.
- **MERGE-17. Ending.** The merged stream ends as its sources' streams do
  ([Stream items](stream-items.md#what-is-not-an-item)): with an error or a cancellation
  ([decision 0032](../docs/decisions/0032-how-a-merged-stream-ends.md)), or normally. These rules hold under
  both stall policies ([decision 0033](../docs/decisions/0033-a-group-that-carries-on.md)).
  - **A normal end** ([decision 0064](../docs/decisions/0064-a-read-can-end-when-it-has-caught-up.md)). When a source's stream ends normally, the merge goes on
    with the others. The source gives nothing more, so once its held events have been released, it no longer holds them back (MERGE-11). The merged stream ends
    normally when every source's stream has ended normally, one that is passed over included, and it has yielded every event, mode change and gap item that it received.
  - **A source's error.** When the merge receives the error that ends a source's stream, it takes
    nothing more from any source, also during a step of MERGE-20. If such a step has begun, it is finished. Then the merge acts on what it had received before the error, in that order.
    Only after that is it settled which sources are still passed over. If a broken watermark is among what it had received, the stream ends for that one (below). Otherwise the merge, in this order:
    1. yields the mode changes and gap items that it has received and not yet yielded and that have no held event of their own source
       before them, each source's in their own order and in any order across sources ([decision 0095](../docs/decisions/0095-a-silent-partition-can-hide-that-another-has-failed.md)). Then it releases every event it has
       received that MERGE-11 still allows, each with the mode changes and gap items that follow it (MERGE-16);
    2. gives up the events it still holds: this run never releases them, so they no longer hold
       back the items behind them;
    3. yields the mode changes and gap items it has received and not yet yielded, each source's
       in their own order, and in any order across sources;
    4. ends with that error.
  - **An error that the merge has not received** ends nothing. Under *wait*, while an idle source holds the group back and the
    read-ahead budget is used up, the merge need not ask a source that holds an event for its next item or its end. So an error can stay
    unseen in the merged stream for as long as that lasts ([decision 0095](../docs/decisions/0095-a-silent-partition-can-hide-that-another-has-failed.md)). The
    reader of the failed partition reports it in its own telemetry. A broken watermark can stay unseen in the same way, and the partition's reader need not know of it ([decision 0103](../docs/decisions/0103-more-exact-rules-for-merging-partitions.md)). In a group that carries on, too, the merge need not ask a source of which it holds an event while the budget is used up. Passing over the idle source can free room, and then the merge can come to the failure. How long that takes has no fixed limit.
  - **A failed source still counts in MERGE-11,** unless it is passed over at that time. A later run may
    receive an earlier event from it, so its end raises no watermark.
  - **In a group that carries on,** the error of a source that has been passed over ends the merged
    stream too. Step 1 uses the release rule of MERGE-20. A source that is still passed over when
    the ending begins stays so. Every active source still counts, a failed one included, but not one that has ended normally and holds no event, and no other
    source is passed over.
  - **A broken watermark** (MERGE-10) ends the merged stream in the same way, but without step 1:
    once the merge has received it, it releases no event, not even one that MERGE-11 allows, except the one of a step of MERGE-20 that has begun. The item that broke the promise is
    never yielded and changes no watermark. The mode changes and gap items that the merge has received come out as in step 3, also those of the same source from behind the break.
  - **A cancellation** by the consumer ends the merged stream at once. It yields nothing more:
    no waiting mode change or gap item, and no error, even if steps 1 to 4 had begun.
  - **Several failures.** The merged stream ends with the first that the merge receives, and does not report the others. A broken watermark
    counts from when the merge receives it, and not from when the merge finds the break ([decision 0103](../docs/decisions/0103-more-exact-rules-for-merging-partitions.md)).
  - **What the consumer sees.** A gap item of step 3 can have a *last known* bound, and a mode change
    a *reference*, that names an event given up in step 2. No checkpoint passes such an event,
    since it was never released. A resume looks for the event that the checkpoint names, which can be an earlier one. If the
    checkpoint holds a start to make again, that start can have moved past the event given up ([ITEM-19](stream-items.md#starts-and-resumes)). The consumer may then receive
    the gap item again, with the same or other bounds, or not at all.
  - **What depends on timing.** How many events come before the error, and which items step 3
    yields, depend on what the merge had received. As long as every source keeps its
    watermarks, the events released before a source's error are, under *wait*, the first part of the
    order that MERGE-11 gives.
  - Which failures end a partition's stream: ITEM-21 and [ITEM-22](stream-items.md#what-is-not-an-item) say it for the files, and [EVENT-4 and EVENT-5](event-model.md#fields) for an event that cannot be used. Others are
    [#27](https://github.com/pcshrosbree/spruit/issues/27)'s.

## Stall policy

- **MERGE-18. Each group names its stall policy** ([decision 0013](../docs/decisions/0013-mixed-broker-groups-through-connectors.md)):
  *wait*, which keeps the order, or *carry on and emit a gap item*.
- **MERGE-19. Wait.** The merge releases nothing that MERGE-11 does not allow, however long a
  source is idle. The order is that of MERGE-11 on every replay.
- **MERGE-20. Carry on** ([decision 0033](../docs/decisions/0033-a-group-that-carries-on.md)). The
  merge can *pass over* a quiet source. A source that is not passed over is *active*.
  - **Release time.** Every event of the merged stream has a release time, and the merge key uses it
    in place of the merge time: release time, then source id, then sequence number. It is the event's
    merge time, unless this rule moves it. Under *wait* it always is the merge time.
  - **The release rule** is MERGE-11 with release times in place of merge times, and only the active
    sources count as *r*. The watermark of an active source that holds no event is the later of its
    watermark under MERGE-10 and the release time of the last event received from it.
  - **When a source is passed over.** An active source whose stream has not ended *blocks* while the merge holds an event, and
    the source, holding none, keeps the earliest held event from being released. The merge measures,
    on a monotonic clock, how long it has held an event without releasing one. The measuring pauses
    while the consumer is not asking for an item, and each release starts it again from zero. A
    request stands until it is answered, even if the consumer has given up the wait for it
    ([decision 0056](../docs/decisions/0056-a-wait-limit-and-how-far-behind-a-read-is.md), point 7).
    A merge that runs only while it is asked looks at the clock when it is next asked, and what it
    can receive then counts as received. When the merge sees that the group's set time is up, and a source still blocks, every source that blocks at that moment is passed over. That is final, and a *step* begins: the gap items of these sources, and then the first event that the rule above now allows ([decision 0103](../docs/decisions/0103-more-exact-rules-for-merging-partitions.md)). Exactly one event belongs to the step. Others follow by the ordinary rule. An item that the
    merge has received before it looks counts first. A source that has yielded nothing yet can block, and be
    passed over, like any other. One time is enough for the whole group, because all the sources that
    block at one moment have done so for equally long. Each release needs every source not to block.
    Once the merge holds an event, and until the next release, the earliest held key can only stay the
    same or become smaller. A source can stop blocking in that time, but none can begin to.
  - **The merge never waits on a full buffer** (MERGE-11). That holds for a source that blocks, and for one that is passed over.
  - **The gap item.** For each source that it passes over, the merge yields one gap item, right before
    the event that it releases next, in the order of the sources' ids: *last known* is the last event
    released from the source in this run, or if there is none, the event of an entry after a released event, or `null`;
    *next found* and *requested* are `null`; the reason is `source-stalled`. It says that the source was
    passed over, not that events are missing. The step begins before the first of these gap items, when the merge sees that the time is up. Whatever the
    merge receives during the step, a source's event or error included, it acts on after the event has been
    released. So the floor of a source that comes back meanwhile (below) goes by that event. Only a cancellation comes between.
  - **While a source is passed over,** its mode changes and gap items are yielded as soon as they are
    received, or right after a step that has begun (MERGE-16), since every event it has yielded has been released. They do not make it active.
    What a watermark item from it does is open with ITEM-8
    ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
  - **When it comes back.** The next event that the merge receives from it makes it active again. The
    merge then sets the source's *floor*: the release time of the last event released, or one
    millisecond more if the source's id sorts before that event's; or the last watermark that the
    merged stream has yielded, if that is later. There always is a last event released, since the merge
    releases one whenever it passes over a source.
  - **Moving events up.** An event's release time is the latest of its merge time, its source's floor,
    and the release time of the event before it from the same source. So events of one source can
    share a release time, in the order of their sequence numbers.
  - **Watermarks.** The group's watermark (MERGE-15) is taken over the active sources that count there, with release
    times in place of merge times and each source's watermark as in the release rule above. It promises
    that no later event has an earlier release time. MERGE-10's checks of a source's own watermarks
    stay in merge times, come before an event is moved, and go on while the source is passed over. Which advances the merge yields can affect
    a floor, so MERGE-15's freedom to skip some has to be narrowed when merged watermarks are specified
    (ITEM-8).
  - **Checkpoints and restarts.** An entry after a released event holds its merge time, never the release time. A new run
    starts with every source active and no floor. So the order holds within a run only, and an event
    delivered again can have another release time.
  - **Settings.** The length of the time, whether it has a default, and its name are open, for stage 4
    ([#31](https://github.com/pcshrosbree/spruit/issues/31)). It is not one of the reader's switching
    settings ([#28](https://github.com/pcshrosbree/spruit/issues/28)).

## Canonical form

The merged stream uses the canonical form of [Stream items](stream-items.md#canonical-form),
with one more field inside each line's object: every `event`, `mode_change` and `gap` object
carries `"source"`, the source's id. The other fields are as the source yielded them, the
event's `merge_time` included; `enqueued` stays the event's own enqueued time. The merged
stream's watermark items carry no source, since they are the group's (MERGE-15). In a group that
carries on, every `event` object also carries `"release_time"`, a time, whether or not the event was
moved (MERGE-20). Under *wait* the key is left out, since it would repeat `merge_time`.

```jsonl
{"event": {"source": "eventhubs/ns/hub/0", "seq": 2, "enqueued": "2026-12-17T22:21:08.000Z", "origin": "files", "merge_time": "2026-12-17T22:21:10.000Z"}}
```

A merged stream that ends with an error has an `end` line, the last, with the id of the source
that failed or broke its watermark: `{"end": {"source": "...", "error": "..."}}`. For a source's
error, `error` is as in that source's own `end` line; for a broken watermark it is
`watermark-broken`. The `end` line of a merged stream that ends normally has `null` for both. A stream that the consumer cancels has no `end` line.

### Golden merge cases

A golden merge case is written by hand, so no Azure is needed to make one. Each case is a folder
under [`testdata/merge/`](../testdata/merge/):

- **`case.json`:** `{"rules": [...], "about": "...", "sources": {"<source id>": "inputs/<file>.jsonl", ...}}`,
  with an optional `"checkpoints": {"<source id>": {"seq": N, "merge_time": "..."}}`. `rules`
  lists the rule ids the case tests and `about` says what it shows; neither affects the result.
  A source's id is the key in `sources`, never taken from a file name. A source named in
  `checkpoints` resumes after that event, and its running maximum starts at that merge time
  (MERGE-3); every other source is a fresh run. A case's checkpoint is not a full one: `seq`
  names the checkpointed event, after which the source goes on, also if its input is empty, and `merge_time` seeds the
  input's running maximum. A case is invalid if a key repeats in `sources` or
  `checkpoints`, or if `checkpoints` names a source that `sources` does not.
- **Inputs:** one file per source, holding that source's item stream in canonical form. Each
  event's `merge_time` is the running maximum of MERGE-2 over the input's events up to and
  including it, from the source's start. Every input is valid: its events follow ITEM-1, no
  event or watermark item breaks an earlier watermark, and it holds no `end` line. The two
  exceptions are the last line of an input that shows an ending (below), and an `end` line with a `null` error, which can be the last
  line of any input: that source's stream ends normally.
  An empty file is a source that yields nothing. Unlike expected outputs, inputs may hold
  watermark lines, with fixed values (MERGE-13). So that every item's place is fixed
  (MERGE-16), no watermark line comes before a mode change or gap item in the same input.
- **An exhausted input** without such a line is a source that stays idle, with no final watermark implied: a
  partition stream does not end by running out of events.
- **`expected.jsonl`:** in a case without a `script`, what a merge under *wait* yields from the complete
  inputs, without watermark lines, once it can yield nothing more. A test feeds each input's items as the merge
  takes them, interleaving the sources in any order (MERGE-12), and compares once the merge has
  taken everything it will take and yields nothing more. A bounded merge need not take every
  item: it may leave unread the items behind an event it cannot release, and the output is the
  same. Its read-ahead budget, and how a test knows the merge will take no more, are open
  ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **Carrying on.** What a group that carries on yields depends on timing, so a case for MERGE-20 fixes
  it with `"script"` in `case.json`, a list of steps:
  - `{"give": "<source id>", "lines": N, "yields": K}` gives the merge the next N lines of that
    source's input;
  - `{"stall": true, "yields": K}` lets the group's set time run out while the consumer is asking, so
    that every source that blocks at that moment is passed over. How the time is measured needs tests
    of its own.

  In each step the merge yields everything it may, which is the next K lines of `expected.jsonl`, and
  the test compares them before the next step begins. The merge under test needs a read-ahead budget
  that holds what a step gives it. The script gives every line of every input. An `end` line with an error can
  only be the last line given. An event or watermark item that breaks a watermark has to be the last line given, and the only line of its step. An `end` line with a `null` error ends its own source, and the script can go on with the others. No case with a script shows a merged watermark or a resume.
- **Endings with an error.** In such a case for MERGE-17 without a `script`, the last line of exactly one input ends the merged stream.
  It is an `end` line with an error, or an event or watermark item that breaks a watermark (MERGE-10). The test
  gives the merge that line only once the merge has taken every other line of every input, those
  behind a held event included, and has yielded everything it may. So the merge under test needs a
  read-ahead budget that holds them all, and the test needs a way to know that it has taken them.
  In such a case, `expected.jsonl` holds at least one event. Its lines up to and including the last
  event are what the merge yields before the test gives it the final input line. The rest, which
  ends with an `end` line, is what it yields afterwards. The test compares the two parts
  separately. A case is written so that no mode change or gap item is due between the last event
  and the final input line. The error kinds are open
  ([#27](https://github.com/pcshrosbree/spruit/issues/27)), so an input's `end` line that reports an error says
  `example-error`.
- **What no case can show.** Each implementation's own tests are to cover these:
  - *Step 1 of MERGE-17.* A case without a script gives the error only when nothing that may be released is left. One with a script fixes what a step
    yields, and not when within the step the merge receives each line. So the test has to control what the merge has received. For example, it has received an event at 10 from A,
    and a gap item, an event at 20 and an error from B, and has yielded nothing yet. B's gap item comes first, then A's event, then the
    error. B's event is given up, since A could still give an earlier one.
  - *A cancellation:* nothing comes after it.
  - *What the merge receives between the gap items of a stall and their event* (MERGE-20). A script can't give a line between two outputs of one step. For example, B is passed over
    while A's event at 10 is held. The test makes sure that the merge receives an event at 5 from B after it has yielded B's gap item, and before it releases A's event.
    A's event still comes next. The merge acts on B's event after that. The same holds if it receives B's event before it has yielded the gap item, but after it has seen that the time is up.
  - *Two failures* (MERGE-17). For example, A's event at 10 is held, B is passed over, and C has promised 30. During the step, the merge receives an event at 20 from C, which breaks
    that promise, then a gap item from C, and then an error from A. B's gap item and A's event come out, then C's gap item, and then `watermark-broken` for C. If A's error comes first, the merge takes nothing
    more, and the stream ends with that error.
  - *A gap item that comes after a watermark item* (MERGE-16). For example, A's event at 10 is out, and A has promised 30. The merge has received B's events at 20 and 25. It has released the one at 20, and still holds the one at 25.
    Then it receives a gap item from A. That comes before B's event at 25.
  - *Room for a source that holds nothing* (MERGE-11). For example, under *wait*, A offers more events than the budget holds, at 10, 20, 30 and so on, and B holds none. The merge
    still takes B's next event, at 40, and releases A's at 10. The same holds for B's normal end.
  - *An error that the merge has not received* (MERGE-17). Under *wait*, B has given neither an event nor a watermark, and has not ended.
    A fills the budget with events, and one more event stands before A's error. The request stays open, and A's telemetry reports the failure. Then B ends
    normally, and the consumer goes on asking. The merge releases A's events, and ends with A's error. A broken watermark
    can stay unseen just as long. Once the merge has received the item that breaks it, it releases no further event, and ends with `watermark-broken`. How many of A's events come out before that depends on when the merge receives that item.
- **Equality:** the merged stream equals `expected.jsonl` line for line, with one freedom: mode
  changes and gap items that stand between the same two events, or before the first event or
  after the last, may come in another order across sources, each source's own keeping their
  order. In a case with a `script`, that holds within one step, and not for the `source-stalled` gap
  items: they come right before their event, in the order of MERGE-20. An `end` line is always last. In
  a case without one, it follows that a source's lines in the merged stream, without `source`,
  `release_time` and the `source-stalled` gap items, equal its input without watermark and `end` lines, up to just before
  its first event that was not released: a mode change or gap item that comes after an event
  still held is not yet yielded.
