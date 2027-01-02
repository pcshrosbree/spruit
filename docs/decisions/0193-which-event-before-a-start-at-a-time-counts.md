# 0193. Which event before a start at a time counts

> *A read of the files and the hub starts at a time. The reader compares its first event with one from before that time, to see whether events can be missing between them. If the numbers in the files have gone back, the event with the greatest number can be from an older history of the partition. So the last one in the files counts now, and not the greatest. If the files begin again right at their first event from that time on, none of their earlier ones is used for that. And of the events from before that time, the reader now remembers one for each source, and not one in all.*

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0165](0165-events-that-are-gone-at-a-start-at-a-time.md) (what *B* is in a read that uses files too; point 1, for the place without a B; and points 3 and 4, for when the files hold the event right before F) and [0188](0188-what-a-look-at-the-hub-has-shown-at-a-start-at-a-time.md) (its context, for what *the place* is), and [0191](0191-more-events-are-remembered.md) (point 2), where it says that only one event from before T is remembered across both sources
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

*T* is the time at which the read starts. *F* is the first event in the order of the files whose time is T or later, if there is one. *B* is an event from before T with which the reader compares the read's first event. *The place* is the number after B: if the first event has a higher one, events of the read can be missing in front of it. By 0165, B is the event with the greatest number among those before T that the reader has met, and below F if there is an F.

**The numbers in the files can go back.** If a hub is deleted and made again, or after a forced failover, Capture's files can hold two histories of a partition side by side ([0097](0097-capture-files-can-hold-two-histories.md)). Then the greatest number before T can be that of an old event, and it says nothing about the new history. In the first two examples, the files hold 9, and then 3 from the new history, both from before T:

- *A loss without a sign.* The hub has removed 4 and 5. Its oldest event is 6, at T or later, and five seconds later than 9. By 0165, B is 9 and the place is 10. Since 6 is below that, the reader asks no further question, and the program doesn't hear that 4 and 5 may be missing.
- *A needless end.* The hub still has 4, at T or later, and fifteen seconds later than 9. By 0165, that shows another history, so the read ends with `position-mismatch`. But 4 is just the next event behind 3.

**It is the same with an F.** The files hold 5, then 3 from the new history, and then F with the number 6. The hub holds new events 4 and 5, both at T or later. By 0165, the files hold the event with the number right before F, which is the old 5. So the read begins with 6 and doesn't ask the hub. It passes over 4 and 5 without a sign, although the hub has them.

**A too old event can hide another one.** By 0191 (point 2), the reader also remembers the event with the greatest number from before T, if that number is higher than the one of the read's first event, and if it isn't more than ten seconds older. *For example,* the files hold 9, a little more than ten seconds older than the read's first event, and then 5 and 10. The 5 is a tenth of a second after T, and the 10 is later still. The hub still has 4, but no longer 5. The reader opens it at T, and it gives 8, from a millisecond before T, and then 10. The read begins with 5. The 9 is the greatest, and too old. So no event from before T is remembered, and nothing tells of the 8, though the reader had it in hand.

## Decision

This is for a start at a time in a read that uses the files and the hub. *A step back* is an event of the files whose number is equal to that of the event in front of it, or lower, in the order of the files. Files without events don't count there. F can be a step back too. Inside a file, such an event ends the read already, so a step back lies between two files.

1. **Of the files' events, only the last one before T can be B.**
   - *Without an F,* that is the files' last event.
   - *With an F that is no step back,* it is the event right in front of F in the files.
   - *If F is a step back,* none of the files' events is B.
2. **The read begins with F without the hub only if the event right in front of F in the files has the number before F's.** An event with that number from in front of a step back doesn't count. The same holds for the exception in 0165 (point 4) for that case.
3. **If F is a step back, and no event of the hub is B, the place is 0.** The numbers in front of a step back don't say where the new history begins. So if the read's first event comes from the hub and has a number above 0, the reader asks the hub before that event comes out (0165, point 2). Whether a gap item comes then is as before (0165, point 2, and 0188, points 1 and 2). If `start-unavailable` comes, it has 0 as the number asked for. If the read begins with F, 0165 (point 3) says as before whether the reader asks and whether the item comes. *For example,* the files hold 5 and 10, and then F with the number 7. The hub's oldest event is the new 5, at T or later, and the new 4 has gone. The gap item comes before 5.
4. **The events of the hub count as before.** One from before T that an answer has named, or that the read has passed over, can be B, if its number is below F. If there is such an event beside that of the files, the one with the higher number is B.

5. **Of the events before T, the reader remembers one for each source,** and no longer one in all: the one with the greatest number that it has met there. It does so also if that event stands in front of a step back, since it could still belong to the read. Each of the two is judged by itself. It counts if it has a higher number than the read's first event, and isn't more than ten seconds older. In the example, the 8 counts, and a gap item tells of it before 10.
   - *If the read goes past both in one step,* one gap item tells of them. If it passes them one after the other, each gets an item.
   - *Two files can hold different events with that number.* Then the first one in the order of the files counts.
   - *If the event of a source is too old,* no other one of that source takes its place. So of the events from before T, the reader keeps two at most, and not all of them.

## Consequences

- **In the examples, no loss goes unnoticed any more, and the sound read goes on.** The place is never higher than by 0165. So with the same answers of the hub, each `start-unavailable` that came before still comes. Some name a lower number.
- **More starts ask the hub,** with an F or without one. As at every start that asks, the read ends with an error if no answer comes. It also ends, with `position-mismatch`, if the hub's answers don't reach the last event in F's block (0165, point 4). Neither end is new. But both can come now where an event with the number before F's, from in front of a step back, had let the read begin without the hub.
- **A gap item can come although nothing of the read is missing.** That is so if F is a step back, the hub holds nothing in front of the read's first event, and no event of the read was there either. After an ordinary failover it doesn't come: the hub still holds events in front, from before T. A hub that was made again and still has its event 0 brings none either.
- **That item comes again at each new start at the same time,** as long as the files and the hub stay as they are. A program that stops at gaps gets on if it starts at the item's *next found*, or at a later time.
- **Another history can go unnoticed where the read ended before.** *For example,* the files hold 9. Somebody has copied an old file behind it, and that ends with 3. Then the hub was deleted and made again, and its first event at T or later is 4. Before, the read ended with `position-mismatch`. Now 4 comes out, and nothing says that it is from another history. The reader can't tell this from the second example. 0165 names a limit of this kind already: a new hub can have come past the files' last number.
- **A clock that goes back by more than ten seconds can still end a sound read,** in other cases than before. B can now be older than the one of 0165, and the hub's first event is compared with its time.
- **After a failover, a needless gap item can still come,** by 0191: if the read's first event is at most ten seconds later than an old event with a higher number, and the read goes past that number.
- **Within one source, the event with the greatest number can still hide another one.** *For example,* the files end with 7 and 9, both from a millisecond before T, and lack 5 and 8. The hub still holds 5 and 8, both at T, the same 9, and 10 from a second after T. It has lost 7 alone, as after compaction. The read begins with 5, and the hub gives 8 and 9 next. The reader remembers 9, and that comes. Nothing tells of 7. A clock that went back a little is enough for that, and it was so by 0191.
- **An event that is too old can hide another one too.** *For example,* the files hold 9 from eleven seconds before T, and then 7 from a millisecond before T. The hub holds 5 at T, and 8 after T. The reader compares 5 with 7 (point 1), but of the files' events it judges 9 for remembering. The 9 is too old, and nothing tells of 7. Within one history, that takes a clock that went back by more than ten seconds. Otherwise it takes events of two histories.
- **What 0165 leaves unnoticed stays so.** Above all, if the hub's oldest number is already that of F or higher when the reader first asks, the read begins with F, and no gap item comes.
- **If the hub removes an event and keeps an earlier one,** as by compaction, its oldest number doesn't show that. So an event in front of the read's first one can go without a sign. That was so before this record, at every start at a time. It is new only where 0165 had ended the read by comparing a number from in front of a step back, which had nothing to do with the event that went.
- **The specification changes with this record,** in ITEM-18 and ITEM-19. Eleven shared cases come with it. Three of them show what stays: a failover after which nothing is missing, a new hub that still has its event 0, and an event that is remembered. Three are for point 5.

## Alternatives considered

- **Leave the rule, and name the cases as limits.** The reader would pass over events that the hub still has.
- **Take the last event only if the files hold none at T or later.** The third example stays then.
- **If F is a step back, go by the events in front of it that are numbered below F,** by the greatest or by the last one, or by the hub's oldest number if that is lower. Then there are fewer needless gap items. But in the example of point 3, the place would be 5, and nothing would tell of the new 4. The reader would also have to go over the files a second time, and they can have changed by then.
- **For point 5, keep one event in all.** It is one place less. But the example's 8 would go without a sign, though the reader had it in hand.
- **For point 5, keep every event from before T until the read has its first one.** Then none could hide another one. But nobody knows how many there are.
