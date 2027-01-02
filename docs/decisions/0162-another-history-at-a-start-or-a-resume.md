# 0162. Another history at a start or a resume

> *A read uses the files and the hub, and looks for its first event in both. The hub's one has a lower number than the files' one, but is more than ten seconds later. Then the two count as holding different histories, as when a hub was deleted and made again. The read gives a gap item and ends with an error, so that no event of the files is passed over without a sign.*

- **Status:** Superseded in part by [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md) (point 7) and [0055](0055-where-a-read-can-start.md) (point 1): that `Earliest`, a time and a sequence number always begin with the lowest number that fits and that either source holds; [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) (point 9): that a resume always goes on with the earliest later event if neither source holds the checkpoint's event; and [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md) (point 5) and [0165](0165-events-that-are-gone-at-a-start-at-a-time.md) (point 3): that an event of the hub with a lower number than the files' first one always is the first one, with the question and the gap item that can come before it
- **Goes before:** the question and the gap item in front of an event of the hub, in 0165 (point 2) and [0193](0193-which-event-before-a-start-at-a-time-counts.md) (point 3). Neither comes if this comparison ends the read
- **Adds to:** [0062](0062-another-event-under-the-same-number.md) (point 8), [0097](0097-capture-files-can-hold-two-histories.md) (point 3), [0119](0119-a-start-at-an-offset-can-carry-the-number.md), [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md) (point 2), [0165](0165-events-that-are-gone-at-a-start-at-a-time.md) (point 4) and [0177](0177-a-resume-in-the-files-and-the-hub.md) (point 2)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**A start begins with the event that has the lowest number, among those that fit it in either source** (0055, point 1). In one history, that is the oldest of them. A resume goes on in the same way if neither source holds the checkpoint's event (0057).

**A hub that is deleted and made again under the same name begins its numbers again.** We saw that in [one run](../../spikes/results/hub-made-again-run.md). Capture's old files can still be there. *For example,* a read starts at the earliest event. The files begin with 41, and the new hub with 1. By 0055, the read would begin with 1, in the hub, and pass over the events of the files. The reader remembers 41 by now ([0191](0191-more-events-are-remembered.md), point 2), but it can take long until a gap item tells of that one, and it need never come. A start at the number 20 has the same trouble if the new hub has come far enough to pass the check of 0164 (point 2).

**At an offset it is the other way round.** The files hold the event with that offset, and the new hub gives one with a lower number for it. The read begins in the files, and nobody hears that the hub is another one until the files have run out.

**The time can show it.** 0097 uses it for a resume from files alone: an event with a lower number and a time more than ten seconds later shows another history. 0164 and 0165 look at the hub's newest number, and find another history where that is below one in the files. A new hub that has come further passes them. 0165 also compares the hub's first event from the time on with one from before it, if there is one that counts (0193). That says nothing of the files' first event from the time on. 0177 compares the files' next event with the checkpoint's, and not with the hub's.

## Decision

This is for a read that uses the files and the hub. *H* is the hub's event, and *F* the files' one:

- *At a start at the earliest event, at a sequence number or at a time,* each is the first event there that fits the start.
- *At a start at an offset,* this is only for the case that the hub gives another event than the one asked for, and the files hold that one. Then F is the files' event, and H the one that the hub has given.
- *At a resume that looks in the files first,* if neither source holds the checkpoint's event, each is the first event there with a higher number than that one.

1. **If H has a lower number than F, and an enqueued time more than ten seconds after F's, the two sources count as holding different histories.**
2. **The read then ends without an event.** First comes a gap item with the reason `position-mismatch`, which has no *next found*. Right behind it comes the error of that name, as for two events under the same number (0062, point 8). At a resume *after* an event, and at a start after an offset, the item's *last known* is that event, as ever ([ITEM-16](../../spec/stream-items.md#gap-items)). Otherwise it has none. No other gap item comes, and the reader asks the hub nothing more: the hub's oldest number says nothing about the history in the files.
3. **The error gives H and F with their sources, and nothing of their contents.** Its text says that the two don't fit together, and not why.
4. **An event of the hub that can't be read counts too.** Its number, time and offset can be used, or it isn't such an event ([EVENT-20](../../spec/event-model.md)). If one of these can't be used in H or in F, nothing is compared, and the other rules hold. By those, such an H mostly ends the read with the error for that field. At a start at an offset, one whose time or offset can't be used can count as another event than the one asked for all the same ([0184](0184-an-offset-that-the-hub-cannot-be-asked-for.md), point 3), and then the read begins in the files if they hold that one. Such an F ends the read at every start ([0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md), point 1, and [0070](0070-a-file-that-cannot-be-read-ends-the-read.md), points 1 and 10). At a resume with such an F, the read goes on with H if that has a lower number than F and can be used. It remembers F by its number, and by its time too if that can be used.
5. **The checks of 0164 (point 2), 0165 (point 4) and 0177 (point 2) go first,** and name the events that they compare. And where the read begins in the files without the hub, there is nothing to compare: the files hold the wanted number itself (0164, point 1) or the checkpoint's event (0177, point 1). At a start at a time, it is enough if the event right in front of F has the number before F's (0165, point 3, and 0193, point 2).
6. **At a resume, this holds only if every file that could hold the checkpoint's event can be read.** Otherwise [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) decides, as before.
7. **In every other case, 0055, 0057, 0164 and 0165 hold as before.** That is so too if H is later by ten seconds or less. For a live read that has lost its place, [0186](0186-the-look-into-the-files-at-a-lost-place.md) (point 5) has the same comparison.

## Consequences

- **The program hears that the two don't fit together,** and chooses. It can read the files alone, or the hub alone.
- **A sound partition can end with this error,** if the hub's clock went back by more than ten seconds between those two events. The reader can't tell the two apart. The ten seconds are those of 0097, and as there, we have no measurement for them.
- **A new beginning can stay unnoticed, and the old events of the files with it.** That can happen if H has a lower number than F, and isn't later by more than ten seconds. At a resume, it can also happen if H has a lower number than F and can be used, but the time or the offset of F can't be. Then the read begins with H, but for a start at an offset, and unless a check of point 5 or the error for a field that can't be used ends it. If it stays live from there on, it can pass over the old events of the files. The reader remembers F, at a start (0191, point 2) and at a resume (0057, point 6). So as long as it does, a gap item tells of F if the read goes past its number, or if another event comes under it with another time. If one of the two times can't be used, the number alone decides. And a later look into the files can cost F its place, since the reader keeps two of their events at most. Of the other old events, nothing says anything, but for those that the reader comes to remember in another way.
- **Others stay unnoticed at the start, and sometimes behind it.** There, the read begins in the files:
  - if H has a higher number than F;
  - at a start at an offset, if H has a lower number than F, and either isn't later by more than ten seconds, or its time or its offset can't be used;
  - if the new hub holds no event yet, or none any more, at a start at the earliest event;
  - if the read doesn't need the hub (point 5).

  Then the old events of the files come out. Only at a start after the offset of their last event are there none, and the read goes live at once. A check of the hub can still find the difference, or end with the error for a field that can't be used. If the new hub hasn't come as far as they have, it refuses the place, and the read ends with an error. If it has, it mostly gives another event under the last number, or a later one. A gap item then says that something is wrong, at the latest when the files count as stalled. If that event has the same number, offset and time as the last one of the files, the reader takes the two for one (0062). Only a new hub that has already lost its own event with that number, or has left the number out, looks like one from which events have gone by age.
- **The specification changes with this record,** in ITEM-18, ITEM-19 and ITEM-22.

**Not settled here:**

- What a resume in a read that also uses the hub does if the files show another history than the checkpoint's in the way of 0097 (point 3).
- A resume where a file that could hold the checkpoint's event can't be read, and H and F are as in point 1. At a resume *after* that event, if H has the number right after its own, the read goes on with H and without an item (0076), and passes over F.

## Alternatives considered

- **Begin in the hub,** as 0055 has it. A program that reads everything would miss the old history. That the reader remembers its first event doesn't bring it back.
- **Read the files first, and then the new hub.** That may be what a program wants. But numbers would come twice for different events, and a checkpoint couldn't say which history it means.
- **End with the error alone.** The two neighbours, the same number with another time and another history in the files, give the gap item first. One form for all three is easier to handle.
- **Compare at the earliest event only.** The same loss can happen at a number, at a time and at a resume. Where the reader looks in the hub there, it has both events in hand.
- **Let a resume go on with H,** since a gap item comes there anyway. But that item says that events may be missing between the checkpoint's event and H. It doesn't say that the files behind it belong to another history.
- **Ask the hub how far it goes, at the earliest event too,** as at a number (0164). That would find a new hub without events at once, and not only at the end of the files. But then the plainest start of all would need the hub's answer, and would end without one.
