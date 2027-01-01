# 0192. The reader asks the hub if a check brings nothing

> *The files have run out, and the reader checks whether it can go on in the hub. If the check brings nothing, the partition can be quiet, or Capture can have stalled and the hub has lost the events by now. So the reader asks the hub for its newest event behind each such check. A later one than the files have is a sign that Capture has stalled. If nothing comes after that either, and the hub still names a later event, a gap item tells of the loss, unless the files and the hub show two histories.*

- **Status:** Accepted
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree, by delegation
- **Adds to:** [0019](0019-event-fidelity-across-capture-and-the-hub.md) (point 15, "Noticing"), [0062](0062-another-event-under-the-same-number.md) (point 4) and [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md) (point 12, which has the question only while the hub disagrees)
- **Settles:** the open point of [0067](0067-the-readers-set-times.md) on how often the reader asks the hub for its newest event, how long such a question may stay without an answer, and when it asks again, for the question behind a check by choice
- **Supersedes in part:** 0067 (point 2), that the check interval is counted from the end of a check. If the question follows, it is counted from the end of the question
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

*For example,* the files end with event 3. Capture has stored none of 4 to 6, and the hub has removed them before the reader's first check. The check opens a receiver at 3, and nothing comes. Nothing shows that the two sources differ. If the reader only lists the files again, the program never hears of 4 to 6, unless somebody sends a new event.

By 0019 (point 15), the reader asks the hub for its newest number while it waits for the next file. Capture counts as stalled if the hub has held a later event for a set time and no file has brought one. 0067 left open how often the reader asks, how long it waits for the answer, and when it asks again. 0187 (point 12) has the question only for a hub that disagrees with the files, and doesn't say how long it may take.

## Decision

This is for a read that uses the files and the hub, and has come to the end of its files. Its *last event* is the last one of the files, or the one behind which a resume or a start goes on, if the files hold nothing later. A *check* is one by choice ([0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md)): the reader looks whether the hub holds the last event.

1. **Behind each check that has brought nothing, the reader asks the hub for its newest event,** whether the hub disagrees or not. What counts is that a receiver is open when the answer time of the check ends. It doesn't matter how long that one has been open. While the hub disagrees, 0187 (point 12) stays as it is: the question follows each check that brings another event under the last one's number, or nothing, also before the files have run out. At the end of the files, points 3 to 6 hold for it too.
2. **No question follows if the check finds the last event or a later one, or couldn't reach the hub.** If the last event comes, the read goes live. If a later one comes, that is the sign itself. If no receiver is open when the answer time ends, the hub is out of reach, and no question follows, also while the hub disagrees.
3. **The question comes when the check is over, and has an answer time of its own.** That of the check covers the check alone (0067, point 2), and 0067 left open how long the question may take. The reader asks again, with at least a second between two questions, as long as that lasts:
   - *after a question that failed,* if another try can help. If none can, as when the right to ask is refused or there is no token, the question ends at once and shows nothing, and the read goes on. By [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (point 10), a failure in a check by choice never ends the read, and the same holds for the question behind it;
   - *after an answer that is older than what the reader knows:* its newest number is lower than the last event's or than that of an earlier answer, or it names no event at all. What it has named still counts by point 4. While the hub disagrees, the reader compares an answer only with the last event and with the other answers to the same question. A hub that was made again can name less for a long time, and the highest number counts anyway (point 4). At the switch after a stall, no answer is compared with an earlier one, as before (0187, point 2).
4. **A later number than the last event's counts as a sign that the hub is ahead,** from then on, also if a later answer doesn't name it. The event is then one that the hub has named, and so is the oldest one of the answer, if it is later than the last event. So the reader remembers it, and it holds back no check (0187, point 6, and [0191](0191-more-events-are-remembered.md)). While the hub disagrees, the number still counts, and the reader remembers nothing (0187, points 6 and 12). The highest number of a later event that the hub had named or shown before it disagreed counts on in the same way: the reader forgets those events (0062, point 3), but not that the hub was ahead. That lasts until the files have come to the number, or until the read goes live, as it does once the hub agrees again. At a jump in a live read, what the hub had said before it disagreed counts for nothing (0191, point 4), and that stays so. Here it counts, since the files have run out, and the old number is the only sign. *For example,* the files end with 3, and the hub has named 9. Then a check finds another event 3 there, as in a hub that was made again. If no file comes for the silence time, the switch is due. Its receiver brings the other 3 again, and the read ends with the error for the mismatch (0062, point 4). Otherwise the read would only go on waiting. If no file brings an event for the silence time of the files, the switch to the hub follows, as 0187 has it. That makes sure once more before anything is called lost.
5. **Any other outcome shows nothing.** That is so if the newest event is the last one itself, for another event under its number, and for a question without a useful answer. The read goes on waiting, and the reader asks again behind the next such check.
6. **The time of the question doesn't count for the silence of the files** (0187, point 10), and the wait behind the check and the check interval begin after it. By 0067, the reader goes on reading files while it waits for the answer. At the end of the files, there is only the next listing, and by 0187 (point 9) listings and checks take turns. So that listing waits for the question too, for one answer time at most. Two things do end the read: a failure of the program's own retry strategy, which 0187 (point 11) takes out of 0110's rule, and a lack of memory. One failure of the strategy doesn't: if its `Ended` fails for a wait that the reader has given up, that shows in the telemetry alone (0187, point 8).

## Consequences

- **A program hears of a loss that would stay hidden otherwise.** In the example, the hub names 6, and goes on doing so. After the silence of the files, two receivers bring nothing, and one more listing shows no new file. Then the mode change `files-stalled` comes, and a gap item with the reason `live-position-missing`. It names 3 as the last known event, and no next one, since the hub has none to give.
- **A quiet partition stays quiet.** The hub names the files' last event, and nothing follows.
- **It normally costs one question for each check that brings nothing,** so one for each check interval and partition at most. Only if an answer is missing or old does the reader ask again, for one answer time.
- **The program's own strategy hears of one request more** behind such a check. It can be called several times for that one, as for every request.
- **In three rare ways, a gap item can come although nothing is lost.** Each needs a check that has brought nothing and a hub that names a later event:
  - Two more receivers bring nothing either, although the hub still has the events.
  - Capture is later than the silence time of the files, and the hub has removed the files' last event by then. The files would still have brought the events.
  - The hub has named an event that never was, or one of another history, and a file goes past its number.

  0187 accepts the first and the third for its own questions. A program that stops at gaps stops there.
- **More answers can push out an event that the reader knew of.** It keeps two named events, the lowest and the highest (0187, point 6). *For example,* the hub has named 6 and 9, and now names 12. If a file goes from 8 to 10 after that, nothing tells of 9. 0191 accepts this limit, and the question gives it one more occasion.
- **The specification changes with this record,** in ITEM-18. The shared cases are a hub that names a later event, one that names the files' last event, and one whose answers no longer name an event that it has shown at the start.

**Not settled here:**

- **A read that makes no check at the end of its files.** By 0019, it asks the hub too, but no record says when. That is so if the program accepts as much lag as the files bring, a setting that neither library has yet. It is so too if the read has come back from the hub and the files haven't given an event since ([0053](0053-which-source-a-read-uses.md), point 6).
- **A hub that was out of reach for the whole silence of the files.** The read needs it then (0110, point 12), and that is no check by choice any more.

## Alternatives considered

- **Ask nothing if the hub agrees.** It saves the questions. But the loss in the example stays hidden, against [invariant 7](../design/invariants.md).
- **Ask only once the answer could have changed.** The reader can't know that, since events can come and go between two checks.
- **Ask without a check, at a time of its own.** That would be one more time to set, beside the check interval. The check goes first, since it can show more: if the last event comes, the read simply goes live.
