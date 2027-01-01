# 0194. The hub's next event can come before the one in the files

> *A live read has lost its place: the hub no longer has its last event. Capture's files have it, but behind that they can lack an event which the hub still holds. The read then stays with the hub, behind a gap item, and doesn't pass over that event. It goes to the files all the same if the hub's event is much later than theirs, since the two can then be from different histories.*

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Peter Shrosbree; points 3 and 4 by delegation
- **Supersedes in part:** [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) (point 2), [0186](0186-the-look-into-the-files-at-a-lost-place.md) (point 5, and with it points 1 and 2) and [0191](0191-more-events-are-remembered.md) (point 4): that a read which has lost its place always goes on in the files if they hold its last event and another one behind it
- **Issue:** [#27](https://github.com/pcshrosbree/spruit/issues/27), one part of it

## Context

*R* is the last event that the program has had. *H* is the hub's next event: the first one with a higher number that it gives in place of R, or the one after a jump at which the hub counts as lacking R (0191, point 4). *F* is the next event after R in the files.

**If the files hold R, the read goes on there** (0057, point 2), whatever H is (0186, point 5). Mostly that is best: Capture writes what the hub has had, so the files can hold what the hub has removed.

**But the files can lack H.** *For example,* the program has had 20. The hub has removed it, and its next event is 25. The files hold 20, and go on with 26. A read that goes to the files passes over 25, although the hub still has it. A gap item says so, but the event needn't be missing at all. 0057 was written against a fault of the same kind, where the files lack R too. Of the older rules, it says that a reader "would have skipped 3000 to 4999, although the hub still held them".

**H can also be from another history.** A hub can be deleted and made again under the same name, and its numbers begin again. If the new 25 is hours later than the files' 26, it doesn't follow the old 20, though its number fits.

## Decision

This is for a live read that has lost its place, if the files hold R, or an event that counts as R (0186, point 2), and if the hub has given H. A link that has only fallen silent has given none. Then the read goes to the files, as before.

1. **If F has a higher number than H, the read stays live.** The gap item `live-position-missing` comes, from R to H, unless an earlier one covers the break already. Then H comes. An item for an event that the reader remembers comes in front of H as everywhere (0191, point 6). If H is an event that can't be read, its `event-unreadable` comes in its place. The reader remembers F, as it does with the later event of the other source elsewhere (0057, point 6). If only the offset of the files' R differs, no `position-unproven` comes, since the read doesn't go on by that match.
2. **But if H's time is more than ten seconds after F's, the read goes to the files,** as before. An H with the lower number and an earlier time always falls under point 1, however much earlier it is. The ten seconds are those of [0097](0097-capture-files-can-hold-two-histories.md), a number that we chose. The reader remembers H, so `known-event-missing` tells of it when the files go past its number.
3. **If H's time or offset can't be used, and F can be, the read goes to the files too.** The hub can't give that event: the read would end at it. The reader remembers H by its number, and by its time too if only the offset can't be used (0191, point 5). *An H behind a jump on an open link is another matter:* if it can't be used, the read ends with the error for it before the jump is settled, as before, and nobody looks into the files. Nothing is passed over in silence there, since the error is the last thing that comes.
4. **If H's number can't be used, nothing changes.** No look into the files begins, and the read ends with the error for H. In the files, nobody could tell of an event without a number.
5. **In every other case, 0057 and 0186 hold as before.** That is so if H has the number of F or a higher one, if the hub gives no event, and if the files end with R. If F can't be used, whether H can or not, the read stays live (0186, point 8). For files that have nothing new, 0191 (point 7) holds.

## Consequences

- **A program gets an event that it would have missed.** It hears `live-position-missing` there, with H as the *next found*.
- **F still counts.** If the hub gives that very event, it has come, and no item follows. If the hub gives another event under that number, or goes past it, `known-event-missing` tells of F (0191, point 3). If the read loses its place again before that, the rules for a lost place begin anew.
- **The reader remembers F, and not what the files hold after it.** Mostly that is enough: if the hub removes events, its oldest number shows it at the next jump. *But a hub can remove an event and keep an earlier one,* as by compaction, or its oldest number can lag behind what it has removed (0163). *For example,* the files hold 20, 26, 27 and 28. The hub goes on with 25, 26 and 28. It still has 25, or still names it as its oldest event, so the oldest number shows nothing, and no gap item tells of 27. A read that had gone to the files would have given it. The same can happen in every live read.
- **The reader keeps two events of the files,** the lowest and the highest (0191, point 2). If it loses its place several times, and finds another F each time, one between the two can be forgotten. If the hub never gives that one, nothing says so. That limit is 0191's.
- **If the clock of one and the same hub went back by more than ten seconds,** H can look like an event of another history. Then the read goes to the files, and H doesn't come out, though a gap item tells of it. That was so before.
- **If that clock went back just between R and H,** the read stays live, and gives H, which is right. If the read loses its place again at H, the files' R is lower than the last event, and more than ten seconds later. If the files still lack H, the read can then end with `position-mismatch` (0186, point 6), although nothing is wrong.
- **A hub that was made again can still pass for the same one,** if its event is later than F by ten seconds or less. 0186 names limits of this kind.
- **The specification changes with this record,** in ITEM-18. Three shared cases come with it: one where the read stays live, one where the hub's event is much later, and one where the hub has another event under F's number.

## Alternatives considered

- **Always go to the files if they hold R.** The program misses an event that the hub still has, and always hears of it. And it would get the later events that the files hold, also one that the hub loses without a sign ("Consequences"). But it misses the first event for certain. The other loss takes two rare things at once: files that lack an event, and then a hub whose oldest number hides what it has lost.
- **Stay live whenever H has the lower number.** A program could then take the events of a new hub for a continuation of the old one, and save its place among them, behind an ordinary gap item.
- **Give H from the hub, and then go to the files for F.** The hub can hold more events between H and F, and the files lack them.
