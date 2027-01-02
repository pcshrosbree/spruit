# 0186. The look into the files at a lost place

> *A live read has lost its place, because the hub no longer holds its last event. The reader then looks for that event in Capture's files. This record says what holds if the files and the hub seem to come from different hubs, if only the offset of the event differs, and if the look fails. If the two sources contradict each other, the read ends with an error. A hub that works doesn't have to wait for storage that doesn't.*

- **Status:** Superseded in part by [0191](0191-more-events-are-remembered.md), [0194](0194-the-hubs-next-event-can-come-before-the-one-in-the-files.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree; points 1 to 4 by delegation
- **Supersedes in part,** for this look alone:
  - [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) (points 4 and 6 to 8): that the read goes on behind one gap item in every case in which neither source holds the last event, that it can go on with every later event of the files, and that it remembers every one of them
  - [0062](0062-another-event-under-the-same-number.md) (point 8): that two different next events under one number always end the read. That of the files no longer counts if it is too old (point 1)
  - [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (points 1, 5 and 6), [0085](0085-how-long-spruit-waits-for-storage.md) (point 7) and [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (points 10 and 11): that a read ends if it needs a file or a request and doesn't get it, and that no gap item comes for that
  - [0067](0067-the-readers-set-times.md) (point 2): that further requests don't start the answer time again
- **Adds to:** [0062](0062-another-event-under-the-same-number.md) (points 3 and 8), [0097](0097-capture-files-can-hold-two-histories.md) (points 3 and 7) and [0098](0098-when-only-the-offset-differs.md) (points 2 and 4)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

*R* is the last event that the program has had. *H* is the first event that the hub gives in its place, if it gives one. *F* is the first event behind R in the files.

**The files can hold what the hub has removed.** So a live read that has lost its place looks for R in the files too, before it says that events may be missing (0057). If the files hold R, the read goes on there. If neither source holds it, the read goes on with the earlier one of H and F, behind one gap item.

**That rests on one order of numbers for both sources.** If a hub was deleted and made again under its name, its numbers begin again, and files of the old one can still be there. Three examples:

- *Old files behind a new hub.* The program has had event 5 of the new hub, and the hub's next event is now 40. The old files have no 5, and go on with a 6 that is three weeks older than the new 5. By its number, it would come next.
- *A hub made again while the link was away.* The program has had event 5, from 9:00. The files go on with the same hub's 50, from 9:30. At 10:00 the hub was made again, and the oldest event that it still has is 40, from 14:00. By the numbers, 40 comes before 50. By the time, it comes hours later.
- *Files that show the new hub.* The program has had event 500, from 9:00. The hub was made again at 9:30, and its first event is now 700. The files hold 0 to 450 of the new hub. By the numbers, those come before 500. By the time, they come after it.

**Two more things were open:** what an event counts for if only its offset differs, and what follows if the look fails, since storage doesn't answer or a file can't be read.

## Decision

1. **If the files don't hold R, an F that is more than ten seconds earlier than R doesn't follow it,** even if its number is higher. The files then count as holding no later event, and the reader doesn't remember F. The ten seconds are those of 0097. If the files do hold R, what stands behind it comes next, whatever its time is.
   - *F is compared with R first,* and only an F that can follow R is compared with H.
   - *If F's time or its offset can't be used,* the read doesn't go on with it. If the time can be used and shows that F is too old, the above holds. Otherwise the files count as holding no later event here too, also if the hub gives nothing or refuses the place, but the reader remembers F by its number, and by its time too if that can be used. If H has a higher number, the gap item from R to H covers F, and F's error doesn't come. If H has F's number, and both times can be used and differ, the read ends with the error for F.
   - *Another event under R's number* is another matter: the read ends then, if the hub doesn't hold R either (0062, point 2). That holds also if a file beside it can't be read. If the time or the offset of that event can't be used, nobody can tell whether it is R. Then the look has failed (point 7).
   - *If the files disagree already* from an earlier check (0062, point 3), the reader only looks for R there. Points 1, 5 and 6 don't apply then, and no second item comes for the disagreement.
2. **If the files hold an event with R's number and time and another offset, that counts as R.** The read goes on in the files, and a gap item with the reason `position-unproven` comes behind the mode change, as at a resume.
3. **The same holds when this read goes back to the hub.** If the hub gives an event with the number and the time of the program's last one, and another offset, that counts as the last one, as at every other switch to the hub. The gap item comes again, by [0169](0169-a-probable-match-in-the-hub-names-no-next-event.md) without a *next found*.
   - *It makes no difference whether the files have given an event in between.*
   - *The hub's event is compared with the last one that the reader gave out,* as 0098 has it for every switch. If that one came from the hub, and the files have given none since, the hub's own offset is the measure, and not the one in the files. If the event comes back with it, the match is exact, and no gap item comes.
4. **The reader searches for R as at a checkpoint** ([0177](0177-a-resume-in-the-files-and-the-hub.md), point 1).
5. **If the files don't hold R, and H has a lower number than F and is more than ten seconds later, the read ends.** If they do hold R, the read goes on there, whatever H is. The two events are from different histories, and nothing says which one the program wants. The program gets a gap item with the reason `position-mismatch`, with R as the *last known* and no *next found*, and then the error of that name. The error names H and F. It carries the rule for two events under one number (0062, point 8) one step further. It takes a number, a time and an offset that can be used in both.
6. **If the files hold neither R nor another event under its number, and the search finds an event with a lower number and a time more than ten seconds after R's, the read ends too.** The numbers have begun again (0097, point 3). The items are those of point 5, and the error names R and the first such event. Its offset has to be usable. This goes before what F and H say, and it holds also if the hub has given nothing or has refused the place.
7. **If the look fails, the read stays in the hub.** The files then bring the read over neither with R nor with F, and 0057 says what follows, as if they held neither: normally the gap item `live-position-missing`, and then H. The look has failed if it can't tell whether the files hold R: a page of the listing or a part of a file hasn't come, a file that could hold R can't be read, or the look has given up (point 8).
   - *If the only fault is a file that is damaged or in the archive tier,* what the other files show still counts, in the same order: R itself, another event under its number, point 6, and then an F that point 1 doesn't rule out. If F has H's number and another time (0062, point 8), or if point 5 fits, the read ends. If F has the very next number after R's and is the first event in its file, the read goes on there, behind the same gap item as without the damaged file. No event fits between the two, so the damaged file can hide nothing that comes before F. Otherwise the read doesn't go on with F, since the file that can't be read could hold what lies between. It only remembers it.
   - *Beside any other fault,* R itself still counts if the search comes to it, and nothing else does. Such a fault is a request that has failed, a file that has changed or gone, one that Spruit refuses for another reason, or an event under R's number with a field that can't be used. At that event, the search ends.
   - *If the hub has refused the place,* there is no receiver to stay with. The read ends with that refusal, but for point 6.
   - *A failure of the program's own strategy, a lack of memory and a cancellation* end the read, as everywhere.
8. **The look gives up when it has made no progress for one answer time** (0067). *Progress* is that a request of the look has brought what it asked for, or that bytes of a file have come that the look didn't have yet. A page of the listing counts once it is whole. The time runs from the first request on, and each progress begins it anew. It runs on through the waits between two tries, and while the reader waits for a token or for the strategy.
   - *So a look that gets on has no limit,* however many files it has to open.
   - *The other limits hold beside it.* If a page of the listing doesn't come, the look has failed. If a request for a file fails, the search goes on without that file. If another try could have helped, the limit that the search shares from then on begins (0130, point 8), and the look has failed if that one is over first.
   - *The look goes on until the reader has what stands behind R,* if the files hold R: the next event, or the end of the files. If a request fails before that, if a file can't be read there, or if the look gives up, the read stays in the hub, behind the gap item. It stays there too if the time or the offset of the next event can't be used. That event has been seen, so the reader remembers it as in point 1, whatever its time is. From the mode change on, the usual rules of the files hold, with 0130, point 11.

## Consequences

- **A forced promotion can break a link and use numbers again.** An event with the same number, enqueued in the same millisecond, would pass as the last one. We have seen none, and the item says that the match is unproven.
- **With `Gaps.Stop`, such a read ends at the first probable match.** To go on, a program gives a function that lets this reason pass (0098). It then gets the item on the way to the files and on the way back.
- **No event of an older hub comes out at a lost place,** if it is older by more than ten seconds.
- **An event of this very hub can be let go as too old,** if its clock went back by more than ten seconds. If the hub has removed that event and still gives an earlier one, as after compaction, no item names it, although the reader has seen it in the files. To remember it would be worse: an event of an older hub would then end a sound read as soon as the hub goes past its number.
- **A program hears of a hub that was made again** if the files and the hub show it, and can choose a new start. A new start from its checkpoint can end in the same way, as long as the reader finds the same events.
- **A sound read can end** if the hub's clock went back by more than ten seconds, and points 5 or 6 then fit.
- **Some new histories still go unnoticed.** If H has a higher number than F, or a lower one and is at most ten seconds later, nothing shows that it is from another hub.
- **A live read can go on where a new start from its checkpoint ends.** That is so if the old files have no event under R's number. At an old F, a resume ends with an error (0177, point 2), since it has nothing but the checkpoint to go by. A live read has had R from this very hub.
- **An outage of storage doesn't end a live read.** The price is that the program goes past events that the files may hold. The gap item says so, and a program that lets gaps pass doesn't get them.
- **A look can be given up although storage would still have answered,** if one answer takes longer than the answer time to begin. On the other hand, bytes that come very slowly keep a look going.
- **The program gets nothing while the look runs,** and that can take a while. The search goes from the last file back to one that begins at R or before it. If the hub keeps events for a week and Capture writes a file every five minutes, that is about 2,000 files, with a request for each. A program can cancel at any time.
- **The hub goes on removing events meanwhile.** If the read stays there and more have gone, the item says so.
- **The specification changes with this record,** in ITEM-17, ITEM-18, ITEM-22, ITEM-24 and ITEM-25. It lands with the first language in which a live read goes back to the files.

**Not settled here:**

- H is more than ten seconds earlier than R.
- What a probable match means if a live reader compares the hub with itself, as when it opens the hub again after a break (0098, point 4).
- How the search could find R with fewer requests.

## Alternatives considered

- **For point 1, end the read, as at a resume.** It is one behaviour for both. But the old event throws doubt on the files, and not on the hub. A new start would end in the same way, as long as the old files are there.
- **For point 2, don't count it.** Then a read of a hub with two regions would never find its way back to the files.
- **For point 3, don't count it.** Then such a read would stay in the files, and behind, until they stall.
- **For point 3, count it only if the hub's epoch hasn't changed.** In our [run with two regions](../../spikes/results/geo-replication-run.md), the epoch rose at planned promotions and between promotions too. So it doesn't tell whether events were lost.
- **For points 5 and 6, go on behind a gap item, as 0057 has it.** 0057 turned down an error, since "the gap item says the same". Here it doesn't. The item would say only that events may be missing, and not that the next one may be from another hub, or that the files hold new events which the read passes over.
- **For points 5 and 6, go on, and give the item the reason `position-mismatch`.** Then only a program that looks at the reason learns why.
- **For point 7, end the read with the failure.** A program could start again once the files can be read. But every live read that loses its place during an outage of storage would end, although the hub works.
- **For point 8, one answer time for the whole look.** With many files, a sound look takes longer, and just then the files hold what the hub has removed.
- **For point 8, the limits of the requests alone.** A program can switch them off, and an outage would then hold up a live read without an end.
