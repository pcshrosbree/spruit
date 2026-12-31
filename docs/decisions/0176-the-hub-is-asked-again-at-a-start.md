# 0176. The hub is asked again at a start

> *A read of the hub starts at a sequence number, at a time or at the newest event. It asks the hub up to two questions before its first event comes out. If one fails for a moment, or the answer is too old, the read now asks again, until the answer time is over. Before, one busy moment of the hub could end a sound read.*

- **Status:** Superseded in part by [0183](0183-which-failure-ends-a-live-read-after-a-silence.md)
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md) (point 4): that the read ends as soon as the second question has failed or got an answer that is too old. And [0166](0166-when-a-live-read-hears-nothing.md) (point 1): that an answer with a lower newest number than an earlier one is none at a jump alone
- **Adds to:** [0163](0163-events-that-the-hub-removes-under-a-live-read.md), whose way of asking again holds here too; and [0165](0165-events-that-are-gone-at-a-start-at-a-time.md), for the first question of a start at a time
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**A start in the hub asks up to two questions.** The first asks how far the partition goes, when the reader looks for the start. The second asks for the hub's oldest number, if the first event comes with a higher number than the place of the start (0161, point 3, and 0165, point 2). There is no second question if a gap item has covered the start already (0166, point 8).

**By 0161, at a number and at the newest event, the reader asks the second question once.** Without a useful answer, the read ends with an error. No record says whether the first question is asked again after a short failure. *For example,* a read starts at 47, and the first event is 49. The reader asks, and the hub is busy for a second. The read ends, although nothing is wrong.

0161 had looked at asking again, and didn't choose it, since only late answers after a forced promotion spoke for it. Since then, 0163 has brought in a way of asking again for a jump in a live read, and [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md) uses it for a start in the files and the hub. 0165 has it for the second question at a time. So the way is there, and it should hold for each question at a start.

## Decision

This is for a start in the hub, at a sequence number, at a time or at the newest event. It holds too where 0164 (point 5) leaves the first event to the hub in a read that also uses the files.

1. **The reader asks both questions again as at a jump** (0163, points 3 and 4), until the answer time is over. At least a second lies between the beginnings of two tries. Each question has its own answer time, and all its tries share that. The limit for the hub (0110, point 2) doesn't run during the first question: it begins when the reader first opens the hub.
2. **It does so after a failure for which another try can help,** as when the connection broke off or the hub was busy. After any other failure, such as a right that is refused or a missing token, the read ends at once, as before. It also ends at once if the program's own strategy fails while a token is fetched.
3. **It does so too if the answer to the second question is too old.** An answer counts if it reaches the event in hand, and the newest number that any earlier answer of this start has named. 0161 asked only for the first of the two. After a silence or a break it stays different: there, each answer counts as it is (0166).
4. **Each answer still shows what the hub had,** also one that is too old (0164, point 8).
5. **If no answer has counted when the answer time is over, the read ends with an error that says so.** For the second question, the event in hand doesn't come out.

## Consequences

- **A sound read no longer ends because of one short failure or one old answer.** It can still end if the hub gives no useful answer in the whole answer time.
- **A start that fails can take longer to say so,** up to one answer time for each question.
- **Nothing can be missing without a sign because of this:** no event comes out before its question is settled.
- **There is one way of asking again,** at a start and at a jump. What differs is the end: in the middle of a read, a gap item comes, and the read goes on (0163).
- **The specification changes with this record,** in ITEM-18, ITEM-19 and ITEM-25. No shared case shows it, since none of their steps makes an answer fail. Each language has tests of its own.

## Alternatives considered

- **Ask once, as before.** It is less code. But a sound read ends because of one busy moment, and the hub alone would have a rule of its own.
- **Go on with a gap item, as at a jump.** The program would get its events. But at a start it has had nothing yet, so an error costs it little, and it can simply start again.
