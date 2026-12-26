# A model of the merge rules

> *You need none of this to use Spruit. It is for readers who want to know how the rules were checked, and for those
> who change the merge. A partition group merges several partitions into one stream, and their items can arrive in very
> many orders. This model lets a tool look at every state that they can lead to in small examples. The tool found no fault in the
> present rules in these examples. That is less than a proof, and this page says what the examples leave out.*

The rules are in [the merge rules](../merge.md) and in decision records
[0026](../../docs/decisions/0026-merge-time-is-a-running-maximum.md),
[0031](../../docs/decisions/0031-a-gap-item-waits-in-its-place.md),
[0032](../../docs/decisions/0032-how-a-merged-stream-ends.md),
[0033](../../docs/decisions/0033-a-group-that-carries-on.md) and
[0095](../../docs/decisions/0095-a-silent-partition-can-hide-that-another-has-failed.md). If the model and a rule differ, the
rule is right and the model has a fault. "M11" below means MERGE-11, "33.4" means record 0033, point 4, and "Inv 7" means
[invariant 7](../../docs/design/invariants.md).

The model is written in TLA+, and the tool is called TLC. [The model of the retry rules](retry.md#what-a-model-is) explains what a model is,
and what it can't show.

## Words on this page

- A **source** is one partition of the group. Each has an id; in the model, these are 1, 2 and 3. If two events have the same release time, the one from the source with the lower id comes first. If both are from the same source, they keep their order in that source.
- **Merge time:** each event has an *enqueued time*, the time at which the hub took it in. An event's merge time is the greatest enqueued time that its source has reached up to then. After a restart, the saved merge time counts too. If the checkpoint for a released event has only its enqueued time, that time counts instead.
- **Hold and release:** the merge holds an event until no other source can still give an earlier one. Then it releases the event to the program.
- **Watermark:** a source's promise that no event with an earlier merge time will follow. The enqueued time of an event can still be earlier. Its events make such a promise, and so does a watermark item.
- **Block:** a source blocks if it holds back the earliest event that the merge has, because it could still give an earlier one.
- ***Wait*** and ***carry on:*** what a group does about a source that blocks. Under *wait*, the merge waits as long as the quiet partition could still give an event that comes before the earliest one held. So one partition that stays quiet can hold up the events of all the others. A
  group that *carries on* passes over the source after a set time.
- **Release time:** an event's release time is its merge time unless a group that carries on moves it to a later time. The merge orders events by release time.
- **Mode changes and gap items** can come before, between or after events. A mode change says that the reader has switched between files and live reading. A gap item says that events may be missing or that a source was passed over. Such an item is **due** if the merge has received it, has not yielded it yet, and holds no
  event of the same source from before it.
- **Stall:** the set time runs out. The merge yields a gap item for each source that blocks, and right after them the event that they held back. The program gets the gap items and the event one after the other,
  unless it cancels the stream first.

## An example: one millisecond

A group carries on. Source 1 is quiet at first.

1. Source 2 gives an event with the merge time 1. Source 1 could still give an earlier one, so the event waits.
2. The set time runs out. The merge passes over source 1: it yields a gap item for it, and releases the event at 1.
3. Source 1 comes back with an event whose merge time is 1 too.
4. In a copy of the rules with a fault, the merge releases it at 1.

Now two events have the release time 1. In that case source 1's event has to come first, but it came second: the stream has gone
backwards. That is why the rule moves such an event up, to one millisecond after the last event released (M20). The case
`break-noMillisecond` leaves that millisecond out, and TLC finds these steps.

## The files

| File | What it has |
| --- | --- |
| [`Merge.tla`](merge/Merge.tla) | The merge: how it receives, holds and releases, passes over a source, and ends |
| [`MCMerge.tla`](merge/MCMerge.tla) | The items that each source can give in the examples |
| [`cases.json`](merge/cases.json) | The cases: their size, the promises to check, and the result that is expected |

## What is checked

The name in brackets is the promise's name in the files.

**In every state, under both policies:**

- No event comes out twice, and none is left out while a later one of its source comes out. (Inv 14, M9) [P1]
- No mode change and no gap item passes an event of its own source, in either direction. One that is due comes out before any further event of any
  source, except for the one event that belongs to a stall. Once an ending has given up the events that it could not release, the items behind them
  come out without them. (Inv 7, M16, M17, M20, 31.1, 95.3) [P2, P2others]
- No event that breaks its source's watermark comes out. Once the merge acts on such an item, it releases no event any more, and the ending
  begins. No error comes without a cause. (M10, M17) [P3, P3found]
- Nothing comes out after a cancellation. (M17, 32.4) [P4]
- The stream does not end with an error before every mode change and gap item that the merge had received has come out. (Inv 7,
  M17, 32.1) [P5]
- The stream ends normally only if every source has ended normally and everything has come out. (M17) [P6]
- No more than the memory budget is held. What has arrived during a stall counts. (Inv 13) [P7]
- While the consumer asks, there is room for one more item from every source that holds no event and has not ended, for all of them at once. This is judged before an ending, when no item is due, and not from the beginning of a stall until
  the merge has acted on all that arrived during it. (M11, 33.4) [P8]
- After a source's error, the mode changes and gap items that are due come first, and then every event that may still come out. If the error arrives during a stall, the stall's event comes out before them.
  (M17, 95.3) [P22]
- No event comes out while another source could still give an earlier one, or holds one. (M11, M20) [P23]
- If no source can give an earlier event, going by watermarks and held events, the merge sees that it may release one. This also holds
  after a source's error, for the events that may still come out. It is judged once the merge has acted on all that arrived during a stall. (M11, M17, M20) [P25]

**Under *wait*:** at every moment, the events that have come out are the beginning of the one order by merge time, source and place in the
source. The order leaves out an event that breaks a watermark, and what its source gives after a break. P3 checks that no such event comes out. So the order does not depend on when things arrive. If a source fails, how many events come out before the error does depend on that. (M11, M12, M17) [P10]

**In a group that carries on:**

- What comes out never goes backwards in release time, source and place in the source. (33.1, M20) [P12]
- An event is moved only if its source was passed over in this run, and never further than it has to be. (33.1, 33.3, Inv 11) [P13]
- Each stall gives one gap item for each source that blocks at that moment, and for no other, right before the event that they held back, in the order of
  the sources. Only a cancellation comes between them. (33.4, 33.5, M20) [P14, P14event]
- While the merge holds an event and releases none, no source begins to block, as long as no ending has begun. That is why one clock is enough for the
  whole group. (M20) [P15]

**In the end,** as long as the consumer goes on asking for items:

- After a source's error that the merge has received, the stream ends. No quiet source stops that. (M17, 95.1) [P9]
- If every source goes on giving items and ends normally, the stream ends normally. In a group that carries on, this is checked for sources without
  watermark items. (M17) [P11, with P1, P2, P3, P5 and P6]
- A group that carries on never holds events for ever without releasing one, even if a source stays quiet for good. Every event that it has
  received comes out, also from a source that was passed over and came back, unless the stream ends first. (33.2, 33.4) [P16, P16back]
- If failures of several sources arrive during one stall, the stream ends with the one that arrived first. That is the model's reading; see below. (M17) [P26]
- In three examples, a source fails behind its events, the memory is full, and the other source stays quiet. A group that carries on comes to the failure. Under *wait* it may never
  come to it, as record 0095 says. One example has one more event before the error. In the other two, an error or a broken watermark comes next, and the merge doesn't ask for it while its memory is full, which the record allows. (95.1, 95.2) [Heard]

## How a check can fail

Of the 152 cases, 90 have to pass. In the other 62, the tool has to report a broken promise. They show that the checks can fail. Each promise named above is broken in at least one of them:

- **46 cases with a fault in the rules.** Each leaves out or changes one part of a rule, and the check that the case names has to fail.
- **12 cases in which TLC has to find a certain situation,** such as an error that arrives between the gap item of a stall and its event. The case promises that it never
  happens, and the tool has to show that it does. If the tool never got there, the other promises would say nothing about it.
- **4 cases that show what *wait* cannot promise.** If a source stays quiet, the stream may never end, and the program may never hear of an error or a broken watermark behind a full memory.

Some checks could be stricter:

- P25 looks only at whether the merge sees that an event may go. P23 looks at each event that the merge releases. P16 asks whether the merge eventually releases another event or the stream ends.
- P5 and P6 look for items left after the last one yielded from each source. P2 checks for earlier mode changes and gap items that were skipped. P1 checks for events skipped before a later event of the same source.
- P9, P11 and Heard ask only whether the stream ends. How it may end, P3, P5 and P6 check.
- P7 counts what needs room. Watermarks, ends and errors that arrive during a stall are not counted.
- P15 looks at the merge's own view of which sources block. P14 compares that view with the rules, but only when a stall begins.
- P16back also takes a later item of the same source as a sign that the event came out. P1 and P2, checked in the same cases that have to pass, find an event that was skipped before a later event, mode change or gap item.

## How big the examples are

- One to three sources. Each gives at most five items, and at most three of them are events. The times in the inputs lie between 0 and 3.
- Room for two to four items in memory.
- In most cases, each source can give any of a set of inputs, and TLC tries every combination. The largest cases have about 6.3 million states.

A fault that needs four sources, or longer streams than these, would not be found.

## Where the model had to choose

In six places the rules can be read in more than one way. What the model does there is its own choice, and not the rule:

- **When the one step of a stall begins:** as soon as the set time has run out, and not only with the first gap item. An error that arrives between the two waits
  until the event is out.
- **Which failure is the first, if two arrive during one stall:** the stream ends with the first failure that the merge receives or finds (M17). The model acts on what has arrived in the order of receipt. So
  a broken watermark that arrives before another source's error counts as the first, although the merge finds the break only after both have arrived. After an error, nothing more arrives in the model. The model takes nothing new between the stall's event and the moment when it has acted on all that arrived during the stall.
- **When a broken watermark is found, if it arrives during a stall:** when the merge acts on the item, after the stall's event is out, and not when the item arrives (M17, M20). Until then
  the merge goes on receiving. Mode changes and gap items that have arrived behind the break by then come out before the error.
- **A mode change or gap item that arrives after the event before it is out,** when a watermark item stands between the two: it comes out before any further event, also before
  one of another source that could have gone already. Only the event of a stall that has begun goes first. M16 says this clearly only for items that have arrived when their event is released.
- **What the merge may leave unasked behind a full memory:** under *wait*, while a quiet source holds the group back and memory is full, the merge need not ask a source whose event it holds for anything more.
  M17 and record 0095 say that an error can then stay unseen. In the model, a broken watermark can stay unseen too, and a group that carries on may also leave the source unasked while memory is full.
- **Room for a source whose gap item waits:** the item may take the room that is kept for its source. If the source holds no event, its next one has room as
  soon as no item is due.

It also takes these things for granted:

- The set time has no length. Whenever a source blocks while the consumer asks, the time may have run out, but not while an item is due, before the merge has acted on all that arrived during the last stall, or once an ending has begun.
- An end, an error and a watermark need no room in a full memory. The merge may also leave a source of which it holds an event unasked while the
  memory is full, whatever comes next (95.1). Some cases ask what happens in the end if it does.
- The model sees whether a source's next item needs room before it takes the item.
- The merge may receive more before it answers a request, also in a group of one source. There, M11 says that the merge releases each event as it receives it.

## What the model leaves out

- **A watermark item of a source that is passed over.** What it does is open (M20, [ITEM-8](../stream-items.md#watermarks)). The model never takes such an item, unless it breaks an earlier watermark. So
  the source gives nothing more from then on, and what stands behind the item is not tried.
- Batches (M14). In the model, each request is answered with one item.
- Watermarks of the merged stream (M15).
- Checkpoints and restarts. A source can begin with a saved merge time (M3), and that is all.
- How sources' ids are written and compared (M6 to M8).
- How long the set time is, how it is measured, and that the measuring pauses while the consumer doesn't ask (M20).
- Whether an item is a mode change or a gap item, what it says, and what an event contains.

## Run it yourself

You need the same programs as for [the model of the retry rules](retry.md#run-it-yourself). That page also says
[how to read the result](retry.md#how-to-read-the-result). From the repository's root:

```sh
# One case, a few seconds: the missing millisecond
python3 tools/models/check.py --jar tla2tools.jar spec/models/merge/cases.json break-noMillisecond

# The short cases, 126 of the 152: about 15 minutes
python3 tools/models/check.py --jar tla2tools.jar --short spec/models/merge/cases.json

# All cases: about an hour
python3 tools/models/check.py --jar tla2tools.jar spec/models/merge/cases.json
```

The times are from one computer that had other work to do, with two threads.

You can also [run it on GitHub](retry.md#run-it-on-github). Choose `merge/cases.json` there.
