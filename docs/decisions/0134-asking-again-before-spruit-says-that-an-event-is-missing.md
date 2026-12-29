# 0134. Asking again before Spruit says that an event is missing

> *While Spruit looks for the start of a read in the files, a request to storage can fail, and the search goes on without that file. Before Spruit then says that an event is missing, it asks for the file once more. If the file still doesn't answer, and no other file settles the matter, the read ends with that error, and not with a claim that may be untrue.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to, and makes more exact:**
  - [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (points 8 and 9): when Spruit asks for a file again, how the search ends, and that Spruit also asks once more for the rest of the file with the start (point 6);
  - [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (points 5 and 9): Spruit asks again before a read goes past files that can't be read
- **Supersedes in part:**
  - [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (points 6 and 10), at a start at a sequence number: a later file that can't be read for another reason than a failed request doesn't keep `start-unavailable` back, and its error ends the read only if the read gets there (point 4);
  - 0076 (point 9, its last sentence), in the same case: if a request for a later file has failed again, the read ends with the error of that request, also if a file that can't be read for another reason stands before it (point 4);
  - 0130 (point 8), "If it comes to the same file again, Spruit asks for it anew": Spruit asks again only as point 2 says, and a reader that still knows what it needs of the file doesn't have to (point 5);
  - 0130 (point 11), for a request that was sent for the search and failed in one of the ways of 0130, point 8: it doesn't end the read by itself, and Spruit makes a new request for the rest (point 6);
  - [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (point 14), and the sentence on it in 0130 (below point 10), for one case: a request of a search for an offset has brought the event that was looked for, and fails only then. It doesn't end the read by itself (point 6);
  - [0097](0097-capture-files-can-hold-two-histories.md) (points 2 and 3), only if a request has failed. Before the second look, Spruit then asks again for some files. And the search doesn't end with a gap item of point 3 below as long as a later file has to be asked again
- **Issue:** none

This is for a read of files only. No program can read files from storage with Spruit yet.

## Context

**A read can begin at a sequence number or at a checkpoint. Spruit then looks through the files for the place.** If a request that the search needs fails, and another try could have helped, the search goes on. All further requests of the search then share one more time limit (0130, point 8).

**Before Spruit reports a fault in a file, at a number or a checkpoint, it asks again for later files whose request had failed.** Such a file can show that the fault doesn't matter. The records didn't say the same for a gap item.

*For example,* the first file holds event 6 and the second one event 5. A read is to begin with event 5. The request for the second file fails once. Spruit goes on to the first file and finds 6, which is greater than 5. It would now say that event 5 is missing. But the second file holds it, and would have answered by now.

**The numbers fall from one file to the next** only in rare cases, such as when the files hold two histories of a partition (0097). In an ordinary partition, they rise.

## Decision

*C* is the checkpoint's event. *A failed request* is one of those in 0130, point 8: its limit is over, a wait doesn't fit, the strategy refuses or gives up, or no token comes.

1. **A file whose request has failed counts as not heard from yet. As soon as it answers, the search goes on as if it had answered at first,** by all the older rules: with the number and the time with which it begins, with its events, and with its own fault, if it has one. If a part of it had come before the request failed, the whole blocks in that part count as heard. The file counts as not heard from only where the search needs a byte that is missing.
2. **When Spruit asks again.** These steps are for a start at a sequence number and for a checkpoint that names an event:

   | Step | When | Which files Spruit asks for again | What follows |
   | --- | --- | --- | --- |
   | 1 | At a checkpoint: the first look (0097, point 1) hasn't found C | Those that failed in that look, from the last one back | The step ends at the first file that turns out to begin with C's number or a lower one, or when none is left. If it finds C, the search is over |
   | 2 | At a checkpoint: the second look, which goes by the time as well (0097, point 2), goes back and comes to a file whose request failed in the first look and that step 1 hasn't asked for | That file | If it fails again, the look goes on with the file before it |
   | 3 | On the way forward, the search needs a part of a file that hasn't come yet, and a request for that part has failed before or fails now | That file | If it fails again: at a checkpoint, the search goes on behind it. At a number, it would end with that error, so step 4 follows |
   | 4 | The search would end with a fault, as 0130, point 8, has it already, or with a gap item of point 3 | Each later file that hasn't answered, in their order, also behind one that fails again. *Later* means behind the last file that the search has come to on its way forward. If the numbers inside a file don't rise, the way forward ends at that file, and step 4 still asks for those behind it | After each answer, Spruit works out anew how the whole search ends, the first look included. For that it uses the answers that it has. What it then needs and hasn't asked for yet, it asks for, by steps 1 to 3. It doesn't ask once more for a file that has failed in step 3 or 4. If the search would now end with the start, and with no fault and no gap item of point 3, the step is over. Otherwise the next file follows, until none is left |

   *The search would end with a fault also if the event with which the read would begin can't be used.* But if a gap item is due before that event, the search would end with the gap item, and the fault comes only behind it. At a checkpoint, the search is over once it has found C, whatever the next event is like. If it hasn't, [ITEM-19](../../spec/stream-items.md#starts-and-resumes) and point 4 below first decide which other faults count. If one of those ends the read, or another history does (0097, point 3), the next event's fault doesn't come out.

   *At a checkpoint, step 3 begins only on the way forward, after both looks.* The first look also goes through the file that it has chosen, to find C there. If a request fails in that, and the failure leaves the first look without a byte it needs to find C, step 1 follows, from the last file back. If that step reaches the chosen file, Spruit asks for the missing rest.
   *For example,* C is event 5. The first file holds 4, C and 6, and the second one 4 and 7, where 4 isn't later in time than C. The request for the second file fails. The first file brings 4, and then its next request fails. Spruit asks for the second file again. It answers and rules out the first one, so the read gives a gap item and 7, as without a failure.

   *Each file gets one such turn in steps 3 and 4 together,* for everything that the search still needs of it. If a request fails in that turn, the file has failed again, also if another part of it came. A part that nobody has asked for yet gets an ordinary request first, unless the file's turn has begun already.
   *For example,* a later file answers in step 4 and rules out the first one. The way forward now begins there, and goes on into a file of which only the beginning was needed so far. Its next part is an ordinary request.
3. **The gap items of step 4** are those that say that the start is missing, or may be:
   - `start-unavailable`, at a number;
   - `files-position-missing`, at a checkpoint;
   - `position-mismatch`, at a checkpoint, for another event under C's number and for another history (0097, point 3);
   - `file-unreadable`, at a checkpoint, if the program has chosen that a read goes past files that can't be read. A failed request ends such a read too, "whatever the program chose" (0076, point 9).

   `position-unproven` isn't one of them. It says that an event is probably C, and that stays true.
4. **How the search ends after step 4:**

   | The search would end with | If all files have answered, or those that haven't are ruled out by one that has | If one or more haven't answered and aren't ruled out |
   | --- | --- | --- |
   | The start, or that the files don't hold it yet | As without a failure | The read begins. Spruit asks for the others when the read comes to them. That the files don't hold it yet can't come out here, since a file that has failed again is a fault then |
   | A gap item of point 3 | The gap item | The error of the failed request, without a gap item and without an event. If there are several, that of the first file in their order |
   | A fault | That fault, by the older rules | By the older rules, where a failed request is one of the faults: at a checkpoint by the three groups of 0076, point 9; at a number by the order of the files alone. It counts also if its file lies behind the place where the search would end |

   *A file that has failed again counts here only if the search, as it is worked out last, the first look included, still needs a byte of it that is missing.*

   *A file that can't be read for another reason,* such as one that is damaged, is gone, is refused or is in the archive tier, isn't a file that hasn't answered. At a start at a sequence number, suppose that the search on its way forward would end with `start-unavailable`. Such a file behind that place then doesn't keep the gap item back. The events come after it, and the file's error ends the read if the read gets there. If a request for a file has failed again, the second row of the table holds, with the first such request. At a checkpoint, [ITEM-19](../../spec/stream-items.md#starts-and-resumes) says already which such files count.

   *If several requests of one file have failed,* its error is that of the last one, in both rows.

   *If the shared time ends first,* in any step, the program gets the error of the request that started it, and no event (0130, point 10).
5. **A reader that still knows what it needs of a file doesn't have to ask for it again,** also of one that has answered. So two readers can send different requests, and .NET and Rust can differ in what follows:
   - *The shared time ends just when the search comes back to such a file, or a new request for it fails.* One reader can go on where another one gets the error.
   - *More of a file had come to one of them* before the same request failed.
   - *They fetch ahead in different ways.* If a request fails for a part of which no byte was needed yet, Spruit asks for that part afresh (0085, point 5). If the read had begun to need it, the same failure can end the read.
   - *Their parts have different sizes. For example,* neither of two readers fetches ahead, and the search ends in time. A read starts at number 5. A file holds event 6 and then its end, and the request for its end fails once. If one large request had asked for both, it was sent for the search, so Spruit asks for the end once more (point 6), and the read ends normally. With small parts, Spruit asks for the end only once the start is found, and the read ends with the error.
   - *A part fails more than once. For example,* in the same case, the file fails twice at its end, on the way back and then again. A reader that has kept event 6 asks for the end once more for the read. That is the second failure, and the read ends with it. A reader that hasn't kept it asks for the file once more in the search. That is the second failure too, and event 6 has come again. Then it asks for the end for the read, the third request works, and the read ends normally.
6. **A request that was sent for the search, and that fails in a way in which another try could have helped (0130, point 8), doesn't end the read by itself once the start is found.** That is so whenever Spruit sees the failure, also only after it has found the start. The events that are due from the bytes that came come out first. If the read then needs a byte that is still missing, Spruit asks for it once more, also in the file with the start. That request has a limit of its own. If it fails, the read ends with its error. A request that is sent once the start is found ends the read as before (0130, point 11). If the part was needed already when its request failed, every other end gets no second request, for example if the file has changed, is gone, is refused or is in the archive tier, if an answer isn't what Spruit asked for, if the strategy throws, or if memory runs out.

   *Each kind of start has its line here:*

   | Start | A failed request leaves the search without a byte it needs | Once the start is found |
   | --- | --- | --- |
   | At a sequence number; a checkpoint that names an event | The search goes on (0130, point 8) | Point 6 |
   | At the newest event | The search goes on (0130, point 8) | Point 6 has no case: the search itself needs the files up to their end |
   | At a time | The read ends with its error, as before | Point 6 |
   | At an offset, also with a number | The read ends with its error (0093, point 14) | Point 6 |
   | At the earliest event | There is no search | The first failed request that the read needs ends it, as before |

   A checkpoint can also hold a start to make again (0066). Then the line of that start holds.
   *For example,* a read starts at a time. One request brings the first block of a file, whose first event is late enough, and fails at the next block. The start is found, so Spruit asks for the rest once more. If the first block has no such event, the search needs the next one, and the read ends with the error.

*What stays:* at a start at the newest event, the search goes back once and never comes to a file again. So Spruit asks for none again there, and the read ends with the error of a failed request, unless an older record puts another fault before it.

## Consequences

- **If the event is really missing, such a file fails again, and no other file settles the matter, the program gets an error and no event, in an ordinary partition too.** Without step 4, it would get the gap item and the events before that file first, but not after `position-mismatch`, which ends the read in any case. That takes three things at once: a checkpoint or a number whose event is no longer in the files, a request that has failed for good, and another failure when Spruit asks again. A new read can go on from the same checkpoint or number.
- **None of the gap items of point 3 comes any more only because a request has failed.** They say what the search has found. If the files hold two histories, that can still be wrong, as before (0097), also if a later file can't be read (point 4).
- **A failed request can still change with which event a read begins,** if the numbers don't rise from one file to the next. *For example,* the first file holds the events 5 and 6, and the second one 4 and 7. A read goes on after event 5, and event 4 isn't later in time than that. If the request for the second file fails once, the first look finds event 5 in the first file, and the read gives 6. Without the failure, the search would have begun in the second file, and the read would have given a gap item and 7. Step 1 doesn't help here, since the first look has found its event. In the example of point 2, it hadn't.
- **Requests for one file can fail several times before a read ends.** In small made-up reads, for a reader that keeps what has come, it was at most three times in a search at a checkpoint, and twice in one at a number. When the read then needs more of the file, Spruit asks once more, with a limit of its own, also in the file with the start: that makes four and three. A reader that asks again also for what has come already can fail once more in each case.
- **In an outage, the error comes later:** by up to one more time limit, after the events that were due, and by more if the strategy holds a call up. If the program has switched the limit off, that time has no bound. It then depends on the strategy, the credential and how slowly storage answers.
- **The strategy can be asked again at once.** The one more request of point 6 is a new one for it, also if it has just given up on the request before. That is so for every other file already (0130, point 9). The new request can also go out before a wait that storage has asked for is over.
- **A reader that also asks again for what has come already can turn to a file more often, and fail there more often.** But it comes to an end: each new round needs a file that has just answered for the first time.
- **The specification follows** in ITEM-18, ITEM-19 and ITEM-24, with the code.

**Not settled here:** a read can wait for new files, and look for C in those of a later list too. After the hub has confirmed C, a gap item can then have the reason `files-continuity-unproven` in place of `files-position-missing` ([ITEM-19](../../spec/stream-items.md#starts-and-resumes)). Whether Spruit asks again before that one too is open. So is whether it should ask again at a start at the newest event.

## Alternatives considered

- **Ask again before a gap item, and give it if that fails too.** The program would get what can be read. But the gap item could still be untrue.
- **Don't ask again before a gap item.** It is the shortest search. But the gap item could be untrue after a single failure, and a program could take an event for lost that is there.
- **A gap item with a reason of its own,** which says that storage didn't let Spruit find out. It would claim nothing untrue, and the program would get the events before that file. But the read would go on, and so would its checkpoint, past an event that may be there. And each program would have to know one more reason.
- **In step 3, ask again only for a file that has brought nothing.** The failed request has had all its tries already, and nothing untrue would be said. But a file that has brought one good block would then end a read after a single failure, and one that has brought nothing wouldn't.
- **In step 3, ask again once for each part of a file.** A failure of another part would then not end the read. But Spruit could ask for one file as often as it has parts.
- **For point 5, let every reader ask again, in parts of the same size.** That would leave fewer differences, though fetching ahead would still make some. But each reader would sometimes end a read for something that it knows already, and neither language could choose the size of its parts.
- **For point 6, end the read with the old failure.** That is the letter of 0130, point 11, and the program hears of an outage sooner. But a failure that has passed would end the read, and only in the file with the start. And a reader that had to ask for the file again during the search would go on, where another one ends. Point 6 has a case of that kind too, if a part fails twice (point 5). *For the old way:* there would be fewer cases in which two readers can differ, since it would matter less how large their parts are.
- **For point 6, leave out a start at a time and one at an offset.** An outage would show sooner there, and 0093, point 14, and 0130, point 11, would hold there by their letter. But by then the start is found, and it makes no difference how. The same failure would end one read and not another.
- **At a checkpoint, leave out step 1.** It takes fewer requests. But a failure that has passed could then end the read with an error, or let it give an event of the wrong history.
