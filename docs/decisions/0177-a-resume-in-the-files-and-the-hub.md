# 0177. A resume in the files and the hub

> *A read goes on from a checkpoint and uses both Capture's files and the hub. This record settles three moments that were open: how the reader searches the files for the checkpoint's event, what it does if neither source has anything to say, and what follows if the hub first confirms that event and then loses it. A quiet partition waits, and does not end with an error.*

- **Status:** Superseded in part by [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part,** for this kind of read as 0097 does for one of files only: [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 10, that a later file with the checkpoint's number or a lower one is enough to rule out the earlier files)
- **Adds to:** [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), [0097](0097-capture-files-can-hold-two-histories.md) and [0166](0166-when-a-live-read-hears-nothing.md)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**A program that starts again goes on from its checkpoint.** The checkpoint names an event, here C with the number c. The program has had C, and goes on *after* it, or is still to get it, and goes on *at* it. If the files hold C, the read begins there. If only the hub does, it begins there. If neither does, a gap item says so (0057).

**Three things were open** for a read that uses both:

- *The search.* 0097 says how a read of files only looks for C. For a read that also uses the hub, no record said it.
- *Silence.* The files end before C, and the hub's receiver opens at C and brings nothing. Capture may only be behind, and the partition may only be quiet.
- *A confirmation that goes.* The hub names C as its newest event, so nothing is missing. Then the connection breaks before the first event, and the hub no longer holds C.

## Decision

This is for a resume that uses the files and the hub, and looks in the files first. *F* is the event with a higher number than c at which the search in the files ends, if there is one.

1. **The search of 0097 holds here too** (its points 1 and 2). If it finds C, the read begins in the files, and the reader needs nothing from the hub for that. If it doesn't, the reader opens the hub at C before anything comes out, also if F has the number right after C's. The hub can still hold C, or events between C and F. A file that could hold C and can't be read is another matter: 0076 holds then, and by it a resume *after* C goes on without an item if the hub lacks C and the next event has the number right after C's.
2. **An F that is more than ten seconds earlier than C is no event behind C.** Its number is higher, but it is from another history. This holds if F's offset can be used too, since the error has to name it. *For example,* a hub was made again, and files of the old one are still there, from 6 on. The program has read the new hub up to its event 5. The old 6 must not come next.
   - *If the hub holds C,* the read begins there, and the reader doesn't remember F.
   - *If the hub refuses the read, or can't be asked at all,* the read ends with the error for that.
   - *Otherwise,* also if the hub brings nothing within the answer time, the read ends: a gap item with the reason `position-mismatch` and no *next found*, then the error of that name, with C and F. The ten seconds are those of 0097.
3. **If the files end before C, and the hub brings nothing within the answer time, the read stays in the hub and waits.** From there on, 0166 holds: after the silence time, the reader asks the hub for its newest event.
   - *After C:* if the hub names C, nothing is missing. If it names a later event, and a new receiver brings nothing, a gap item comes.
   - *At C:* if the hub names C and a new receiver doesn't bring it, C itself has gone, and the gap item comes too.
   - *That needs a useful answer of the hub.* Without one, the reader asks again after the next silence, and only the next event brings the item.
4. **If the hub has confirmed C as its newest event, and the connection breaks before the first event, the confirmation has to be made anew.** The new receiver has the answer time to bring C. Then the reader asks the hub again. If it still names C, no item comes. If an event comes first and isn't C, the item comes, also if it has the number right after C's. That last part holds only if every file that could hold C can be read. This is for a resume *after* C. *At* C, the hub can't confirm an event that the program is still to get. If the reader opens the hub anew because the hub has named a later event after a silence, point 3 holds, and it doesn't ask again.

**What stays open:**

- *The files show another history* in the way of 0097 (point 3): an event with a lower number than C's and a later time.
- *The program has chosen to go past files that can't be read.* Two questions in ITEM-19 stay open: where the read goes on if both sources hold the same next event, and whether files that it has gone past are looked at again.
- *F is as in point 2, and a file that could hold C can't be read.* By 0076, the read goes on without an item if F has the number right after C's.
- *The hub has confirmed C, the link has broken or fallen silent since, and the hub has lost C. A file that could hold C can't be read, and the next event has the number right after C's,* whichever source brings it. By invariant 5, such an event is enough to go on without an item. Whether that is still so once the hub had confirmed C is open.

## Consequences

- **A program can start again on a quiet partition,** also if the hub has removed the checkpoint's event by age and nothing new has come.
- **Until the hub has been asked, the program hears nothing** of events that have gone. By default, that takes up to one and a half minutes.
- **An item can come although nothing is missing:** if C has gone from both sources, and the next event has the number right after C's. Behind a file that can't be read, 0076 holds instead.
- **A sound read can end with `position-mismatch`,** if the hub's clock went back by more than ten seconds behind C, and the hub no longer holds C.
- **An event that only the files still hold can be missing without a sign,** in one narrow case: the hub's clock went back by more than ten seconds between C and that event, the hub holds C and a later event, and the one between has gone from it by compaction, or by a forced promotion that lost events ([0105](0105-what-spruit-promises-about-delivery.md), point 1). A live read of such a hub needn't report it either ([known limitations](../design/known-limitations.md#a-compacted-hub-not-tested)). The read goes by the hub then, and takes the old time in the files for another history.
- **The specification changes with this record,** in ITEM-18 and ITEM-19.

## Alternatives considered

- **End the read if the hub brings nothing in time,** as at a start at a number. At a start, the program can choose another one. But a checkpoint is what it has, and each partition that is quiet for longer than the hub keeps its events would end it.
- **Take F as the next event if it has the number right after C's,** without asking the hub, as a read of files only does. It saves a question and a needless item. But [invariant 5](../design/invariants.md) gives that exception to a read of files only.
- **Give no item once the hub has confirmed C,** whatever comes later. Then nobody would hear of it if the hub's answer was a little old and events have gone since.
