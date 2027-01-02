# 0165. Events that are gone at a start at a time

> *A read starts at a time. Events of that time or later can go after the reader has looked at the hub, or between the files and the hub. A gap item now says so if the hub holds nothing any more in front of the first event. For that, most starts at a time ask the hub one more question, and without an answer the read ends with an error.*

- **Status:** Superseded in part by [0162](0162-another-history-at-a-start-or-a-resume.md), [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md), [0183](0183-which-failure-ends-a-live-read-after-a-silence.md), [0188](0188-what-a-look-at-the-hub-has-shown-at-a-start-at-a-time.md), [0193](0193-which-event-before-a-start-at-a-time-counts.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0055](0055-where-a-read-can-start.md) (points 7 and 8), for a start at a time: that events which are gone bring no gap item, and that a time before everything that is held is the same as the earliest event. And point 1, where the hub's clock went back around that time: that the read begins with the first event of that time or later
- **Adds to:** [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md), [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md) and [0166](0166-when-a-live-read-hears-nothing.md) (point 8), which leave a start at a time open
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**A start at the time T begins with the first event that was enqueued at T or later.** The program names no event, so 0055 gives no gap item. Yet events that the program asked for can go before the first one comes out, and nothing says so. Three examples:

- *Between the files and the hub:* the files end with 3, before T. The hub begins with 7, after T. One of 4 to 6 can have been the first event at T or later.
- *Between the hub's answer and its first event:* T lies before everything that is held, and the hub's oldest event is 100. Before the hub gives its first event, it removes all up to 129. The first event that comes is 130.
- *While the reader waits:* T lies ahead, and the hub's newest event is 44. Then 45 to 50 come and are removed, and the first event that comes is 51.

**The hub's oldest number can tell.** If the hub still holds an event in front of the first one that comes, that event is before T, or the receiver would have given it. Then all events in front of it were before T too, and nothing is missing. If the hub holds nothing there, nobody can know.

## Decision

This is for a read that uses the hub. *X* is the first event at T or later that would come out, also one that can't be read. *B* is the event with the highest number among those before T that the reader has met: in the files, as the newest one that the hub names, or as one from the hub that it has passed over. If the read uses both sources, and the files hold an event at T or later, only events with a lower number than the first such one can be B: a later one says nothing about what is missing in front of it.

1. **The place of the start is a number:**
   - the one after B, if there is a B;
   - otherwise 0, if the partition never had an event when the reader looked;
   - otherwise the hub's oldest number in its first answer.
2. **If X comes from the hub and has a higher number than the place, the reader asks the hub for its oldest number** before X comes out. It also asks where point 3 says so for the first event of the files. In every other case it doesn't ask.
   - *If the oldest number is below X,* no item comes.
   - *If it is that of X or higher,* a gap item comes first. It has the reason `start-unavailable`, names the place as asked for, has no *last known* event, and gives X as the *next found*. Then the read goes on.
   - *Earlier answers count too, as in 0161 (point 3).* Of their oldest numbers, the greatest one counts. And if the newest event of any earlier answer was at T or later, and X has a higher number, the item comes whatever the oldest numbers are. A later answer that names a greater number doesn't undo that.
   - *An answer counts for this question if it reaches X, and the newest number that any earlier answer has named.* One that doesn't still shows what the hub had, as above. The reader then asks again until the answer time is over, as in 0164 (point 5).
   - *Without an answer that counts,* the read ends with an error, as in 0161 (point 4).
3. **Let F be the files' first event at T or later.** Before the read begins with it, the first of these cases that fits holds. In all but the first, the hub's answer has to reach the files (point 4):
   - *The files hold the event with the number right before F.* Nothing can lie between the two. The read begins with F, and the reader needs nothing from the hub.
   - *The hub's oldest number is that of F or higher.* The hub holds nothing in front of F. The read begins with F, without an item. It is different if an earlier answer had named a lower oldest number than that of F, and F has a higher number than the place: then the hub has removed something in front of F since, and the gap item of point 2 comes first.
   - *In every other case,* the reader first opens the hub at T. It does so also if the hub's newest event is before T, and doesn't open it at that event, as a read of the hub alone would. Without this look, events that the hub still holds could be passed over.
     - If the hub gives an event with a lower number than F, that one is X, and the read begins in the hub.
     - If its first event has the number of F or a higher one, F is X, and point 2 holds here too if F has a higher number than the place. That is so also if the files hold an event before T: the hub held something in front of F when it first answered, and can have removed it since, as in 0164 (point 5). As there, the answer also has to reach the event that the hub has given.
     - If it gives nothing within the answer time, the read ends with an error that says so.

   If the read begins with F in one of these cases but the first, the gap item of point 2 comes before it also if the newest event of any answer was at T or later and has a lower number than F, whatever the files hold before T.
4. **The files and the hub can hold different histories.** The read then ends as in 0164: a gap item with the reason `position-mismatch` that names neither event, then the error of that name. No other item comes. That is so in three cases:
   - *The files hold events, but none at T or later,* and the hub's newest event has a lower number than the files' last one, or the same number and another time. Or the partition never had an event at the hub.
   - *The files hold F,* and the hub's newest event has a lower number than the last event that the reader can read in F's block. Its time counts for nothing here, since the files' events come from the hub. Or the partition never had an event at the hub. The event compared is the one of 0164 (point 2), since the reader has the whole block in hand. This doesn't hold if the files also hold the event right before F: then the read begins without the hub (point 3), and the check at the end of the files finds out about it.
   - *The hub's first event at T or later has the number of B, or a lower number and a time more than ten seconds after B.* If it is later by ten seconds or less, the clock may have gone back, and the event comes out. The ten seconds are those of [0097](0097-capture-files-can-hold-two-histories.md).
     Whatever the times are, the read also ends so *if the number of that event is lower than an oldest number that the hub had named before the reader opened the receiver that gives it.* Within one history, the hub had removed that event by then. An answer from after the opening shows nothing here: the hub can have removed the event just after it gave it (point 2).

   *In the first two cases, one such answer isn't enough.* It counts as none, and the reader asks again until the answer time is over, as in 0164 (point 2). Only then does the read end. It ends at once if the hub's newest event has the number of the event that it is compared with, and another time.
5. **If the hub gives nothing for the silence time, 0166 holds, with these places.** *M* is the newest event that the hub names. The first of these cases that fits holds.
   - *If M has a lower number than an event that the reader knows from the hub, or the same number and another time,* the hub has gone back, or the answer is old. The reader opens the hub at the newest event that it knows from there, and goes on as at a start at a number whose newest event the hub no longer names (0166, point 8, "If M has a lower number than E"). An event that an earlier answer has named is known too, whether it is before T or not. An answer that the partition never had an event counts here like one with a lower number.
   - *If M is at T or later, and its number isn't below the place,* the reader opens the hub anew. If nothing comes, the gap item of point 2 comes without a *next found*. The first event then comes out without another question and without a second item.
   - *If M has a higher number than B and is before T,* it is the new B, and the reader waits. The same holds if there was no B.
   - *If M is B, or the partition still never had an event,* the reader waits.

**A start at the earliest event stays as it is.** It asks for what is there, and names nothing.

## Consequences

- **A program that starts at a time hears of events in front of its first one that have gone** since the reader looked, or between the files and the hub. The last point here names what stays unnoticed.
- **Most starts at a time ask the hub one more question.** That is so whenever T lies in the middle of what the hub holds. Without an answer, the read ends with an error. That is what happens where HTTPS to the hub isn't let through.
- **A gap item can come although nothing at T or later is missing:** if the events that went were all before T, if there was only a hole, or if the hub removed the events in front of X just after it gave X.
- **The start itself stays what it was.** Every later event follows, also one that was enqueued before T. The checkpoint follows ITEM-19's rules for a checkpoint before the first event.
- **The specification changes with this record,** in ITEM-16, ITEM-18, ITEM-19 and ITEM-25. A shared case shows the first example.
- **What stays unnoticed:**
  - *Events that had gone before the reader looked,* if neither source holds one from before T. A program that wants to know can start at the number 0 instead. The gap item then says that the front has gone.
  - *The hub's oldest number can lag* behind what it has removed. Then the hub seems to hold an event in front of X that has gone. Only an event at T or later that an earlier answer named shows it (point 2).
  - *The files can have a hole around T.* If they hold 3, before T, and then 7, and the hub no longer holds 4 to 6, nothing says that these may be missing. It is the same at a start at a number.
  - *Enqueued times can go back.* An event that is missing in front of one before T can still have been at T or later.
    The read can also begin too late then. For example, 4 to 6 were enqueued at T or later, and 7, the newest, before T. The reader takes T as lying ahead, begins behind 7, and nothing says that 4 to 6 were passed over. If T lies further back, the hub chooses the first event, and no run shows how it does that where times go back. To pass over no event because of its time, a program starts at a number, at a checkpoint that names an event, or at the earliest event.
  - *A new hub can have come past the files' last number.* If its first event at T or later has a higher number than B, it looks like the next one.
  - *A hub can be deleted and made again between its first answer and its first event.* If the old one's oldest number was low, such as 0, the first event of the new one can look like one of the old.
  - *At the earliest event,* the hub can remove events between its answer and the first one, also on a partition that never had one. The start at the number 0 helps here too. It asks the hub too, unless its first event has the number 0.

## Alternatives considered

- **Compare the hub's oldest number with the place,** as at a start at a number. Then each T in the middle of what the hub holds would bring a needless gap item.
- **Close it only where the reader has met an event before T.** That leaves out the second example, and with it a new partition whose first events go.
- **End the read with an error instead of the item.** Then a program could never start at a time that lies in a gap between the files and the hub. It would have to find a later one by trying.
- **Close it at the earliest event as well.** The plainest start of all would then need the hub's answer, and would end without one.
