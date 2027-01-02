# 0188. What a look at the hub has shown at a start at a time

> *A read starts at a time and has no event yet. The reader sometimes looks at the hub's newest event, to see whether it is still the same hub. What such a look shows counts from now on, until the first event comes out. An event that the look brings, and that the read lets go, counts as one that was there. And an answer that the look has refuted no longer counts.*

- **Status:** Superseded in part by [0191](0191-more-events-are-remembered.md) and [0193](0193-which-event-before-a-start-at-a-time-counts.md)
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0165](0165-events-that-are-gone-at-a-start-at-a-time.md) (points 2 and 5): that only the hub's answers show that an event was there, and that every answer does. And [0180](0180-what-settles-a-look-at-the-newest-event.md) (point 3): that a later event which a look has brought only sends the reader back to the start, whatever can't be used in it
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

*T* is the time at which the read starts. *The place* is the number after that of the event with the highest number among those before T that the reader has met. If it has met none, the place is the oldest number in the hub's first answer, or 0 if the partition had never had an event. If the first event from T on has the number of the place, no number lies between the two, and the reader doesn't ask the hub (0165).

**The look.** If the hub names a lower number than before, or the number of its newest event with another time, the reader opens a receiver at the newest event that it knows of (0165, point 5). If the start would open at that very place too, the reader keeps this receiver ([0185](0185-the-receiver-of-a-look-is-kept-where-the-read-begins.md)). Otherwise it lets go of what the receiver has brought, and opens the hub at the place of the start again. Two things can go wrong there. Both take a hub whose clock has gone back, or that contradicts itself.

- *An event is lost, and nobody says so.* The look brings 46, from before T, and 47, from T on. Both are let go. Before the reader opens the hub again, the hub removes them. Then it gives 48, from before T, since its clock went back, and 49, from T on. Now 49 has the number of the place, so the reader doesn't ask. The program never hears of 47, although the reader has seen it.
- *A wrong answer goes on counting.* The hub's newest event is 44. After a silence, an answer names 44 with another time, from T on. The look brings the 44 that was known, so the answer was wrong. But 0165 counts every answer. When 45 comes, a gap item says that an event is missing which never was.

## Decision

This is for a start at a time in a read that uses the hub. It is about whether a gap item comes before the read's first event, and about the place of the start.

1. **An event at T or later that a look has brought counts like one that an answer has named.** If the first event that comes out has a higher number, the gap item of 0165 (point 2) comes before it, also if that first event has the number of the place. It doesn't matter whether the event can be read, or whether its offset can be used.
   - *If its time can't be used,* nobody can tell whether it is from T on. Then it counts too, if its number is higher than that of the newest event known by then, also from this look. The gap item says that events may be missing, and that is so.
   - *Nothing else changes for the start.* An event that a look has brought doesn't raise the number that an answer has to reach (0165, point 2). If it is from before T, it doesn't move the place either: for that, an answer has to name the event, or the read has to pass over it. As before, it can be the newest known event, at which the next look opens.
2. **If a look brings the very event that was known, an answer that had named another event under its number counts for nothing at the start.** Its newest event is neither one from before T nor one from T on, and its oldest number doesn't count either. It doesn't raise the number that an answer has to reach (0165, point 2). The place is what it would be without that answer.
   - *If the look brings a later event first,* nothing is refuted, and the answer counts as before. So it is if the look is over without having brought anything, as while a gap item covers the start. Otherwise such a look stays open ([0180](0180-what-settles-a-look-at-the-newest-event.md), point 1), and the answer isn't judged yet.
   - *An answer with a lower number* is old and not wrong, so it counts as before too.
3. **Behind the first event, nothing changes.** At a jump in the read, every earlier answer counts, also those at the start ([0163](0163-events-that-the-hub-removes-under-a-live-read.md), point 2), and so does one that a look has refuted. An event that only a look has brought doesn't count there.

## Consequences

- **An event that the reader has seen in a look no longer goes without a sign before the first one,** as [invariant 7](../design/invariants.md) asks.
- **At its start, a sound read no longer gets a gap item or an error because of an answer that a look has refuted.**
- **At a jump, a refuted answer can still bring a gap item that isn't due.** *For example,* the hub first names 7, from T on. A wrong answer names 7 with another time, and 5 as its oldest number. The read begins with 3, and 6 comes next, behind a hole in the numbers. No loss is hidden by this.
- **An event that a look has brought can still go unnoticed behind the first one,** if the hub removes it and keeps an earlier one, as by compaction.
- **The specification changes with this record,** in ITEM-19. No shared case shows either point. Both need a look, and the reader makes one only after an answer that contradicts an earlier one. The hub of the cases never gives such an answer: each one follows from what the hub holds and has given. So each library has tests of its own for both points.

## Alternatives considered

- **Keep what the look brings, and don't open the hub again.** Where the start would open at the very same place, the reader does that ([0185](0185-the-receiver-of-a-look-is-kept-where-the-read-begins.md)). Otherwise, events in front of that place can belong to the read.
- **Leave both as they are.** They are rare. But the first one loses an event without a sign.
