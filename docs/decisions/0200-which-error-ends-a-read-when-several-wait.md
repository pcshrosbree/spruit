# 0200. Which error ends a read when several wait

> *A read ends with one error only. Sometimes it has more than one in hand: a sign that the partition has another history, a failure of the program's own retry strategy, a lack of memory, or something else. The program gets the sign first, since a later read may never meet it again. Then comes the strategy's failure, then the lack of memory, then everything else.*

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Peter Shrosbree, by delegation
- **Adds to:**
  - [0183](0183-which-failure-ends-a-live-read-after-a-silence.md): what holds if the strategy fails or memory runs out elsewhere in the read, and not in the question after a silence;
  - [0141](0141-a-gap-item-at-a-start-comes-before-a-lack-of-memory.md): its order holds for every read of a partition, and not only at the start of a read of files only;
  - [0157](0157-a-lack-of-memory-while-spruit-ends-a-request-to-storage.md): what holds once the request is over and the read gives out what it has brought
- **Supersedes in part,** each only for a read that has several errors in hand:
  - *If the strategy has failed and the reader knows of a sign too* (points 2 and 3), that the read ends with the strategy's failure: [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (points 21 and 22), [0104](0104-rare-moments-of-a-storage-request.md) (points 1 and 7), [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (point 16, its last paragraph), [0166](0166-when-a-live-read-hears-nothing.md) (point 6), [0186](0186-the-look-into-the-files-at-a-lost-place.md) (point 7, its last item) and [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md) (points 2 and 11); and 0183 (point 1), that this failure goes before an event whose number doesn't rise;
  - *if the strategy fails as it hears of the hub's answer:* 0183 (its paragraph on a repair, behind point 5), that no gap item comes out then. One that is due does (point 5);
  - *if the strategy has failed or memory has run out,* that the error of the same name follows the gap item `position-mismatch` (point 2): [0062](0062-another-event-under-the-same-number.md) (points 2, 4 and 8, and with them point 10, which says what the error holds), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (point 3), [0097](0097-capture-files-can-hold-two-histories.md) (point 3), [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md) (point 2), [0162](0162-another-history-at-a-start-or-a-resume.md) (point 2), [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md) (point 2), [0165](0165-events-that-are-gone-at-a-start-at-a-time.md) (point 4), 0166 (point 8), [0177](0177-a-resume-in-the-files-and-the-hub.md) (point 2), [0180](0180-what-settles-a-look-at-the-newest-event.md) (point 2), [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md) (points 2 and 3), 0186 (points 5 and 6) and 0187 (point 1);
  - *if the strategy has failed and memory has run out too,* 0141 (point 3) and 0183 (points 1 and 3): that the lack of memory comes behind that item, or goes before a failed question about the first event. The strategy's failure comes;
  - *if memory has run out,* that the read gives out the good events that are due, and then ends with the error that it has met: [0069](0069-the-good-events-before-a-bad-one-are-delivered.md) (points 1, 2 and 6), [0085](0085-how-long-spruit-waits-for-storage.md) (point 7), [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (point 11), [0137](0137-when-memory-runs-out-or-spruit-makes-a-mistake.md) (point 2) and 0187 (point 4). Point 1 says which error comes, and by point 7, a good event can stay away. For that second half also 0093 (points 21 and 22), 0104 (points 3 and 7), 0110 (point 16, its last paragraph), 0183 (point 2) and 0187 (point 11);
  - *if memory has run out and the reader knows of a sign or of a failure of the strategy too:* 0130 (point 16) and 0141 (point 1), that the read ends with the lack of memory after a gap item that is due; 0141 (point 2), that the lack of memory comes alone if the item isn't settled yet (still no item comes, and when one is settled stays as it is there); and 0183 (point 1), that the lack of memory goes before an event whose number doesn't rise
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

No program can read a partition from storage or from a hub with Spruit yet.

## Context

**An error can wait.** The good events in front of it come out first, and so does a gap item that is due (0069, 0183). Meanwhile, the reader goes on working. The program's own retry strategy can fail then, and memory can run out.

*For example,* nothing has come for a minute, so the reader asks the hub, and the strategy throws. At the same moment, events 45 and 46 arrive. They are to come out first, and the strategy's failure waits behind them. Then memory runs out for 46. Which of the two does the program hear of?

**For one request to storage in .NET, that is settled.** If an exception of the strategy had ended the request, that one stays, also if memory runs out afterwards. Every other end of the request gives way to the lack of memory (0093, point 21, and 0157, point 1). If memory ran out first and the strategy fails afterwards, the lack of memory counts (0130, point 13).

**For the read as a whole, nobody had said it.** The two libraries did different things. In the example, .NET gave the lack of memory, and the strategy's failure was lost. Rust gave the strategy's failure. At another place, a failure of the strategy was lost in Rust.

**Some errors say more than that something failed.** *For example,* the hub refuses the place of the last event. Then it may have lost events and stored others under their numbers. A new read can begin in the files and ask the hub nothing, so it may never learn of that.

## Decision

This is for every read of a partition: from the files, from the hub or from both. *The strategy* is the program's own retry strategy, for storage or for the hub. Its failure is an exception in .NET and a panic in Rust.

1. **If the reader knows of several errors when the read ends, the first of these comes:**
   1. *a sign* that the partition may have another history (point 2);
   2. a failure of the strategy (point 3);
   3. a lack of memory;
   4. every other error, by the older rules. Mostly, the next read from the same checkpoint meets it again. A mistake of Spruit's own is among them, as 0157, point 1, has it for a request.

   Two failures of the strategy can wait at once, such as one over a question to the hub and one over a list of files. Which of the two comes isn't fixed, and the libraries can differ there. Either shows the mistake, and the other counts as one that the program doesn't get (point 8).

   It makes no difference which of them came first. The reader doesn't wait for one of them, and after a failure it doesn't go on looking for a sign. Only what it knows when the read ends counts.
2. **A sign is whatever shows that the partition may have another history.** Today, there are three:
   - *The gap item `position-mismatch`.* It comes out, and so the program knows. The error of that name would come behind it. In its place comes a failure of the strategy if there is one, or else a lack of memory (0183, point 3, and 0141, point 3).
   - *The hub has refused the place of the read.* The error for that is the sign.
   - *A number doesn't rise,* from the hub or in the files. The error for that is the sign.

   An event that can't be used is no sign, so the strategy's failure goes before it, as in 0183. Nor is an offset that the hub refuses at a start at an offset (`offset-not-found`): a new read from there meets the same answer.

   *That holds as long as the read would end with that error.* If the rules have put another end in its place, this record goes by that one. *For example,* the hub refuses the place, and the files then show that the numbers have begun again (0186, point 6). Then `position-mismatch` comes out.
3. **The reader knows of a failure of the strategy** once it has taken the outcome of the request, the question or the opening in which the strategy failed. It takes that outcome together with the bytes that had come, and before it makes events from them.
   - *If the strategy fails as it hears that the hub has answered* (0110, point 16), and the answer is a sign, the sign comes first here too. An event with which the connection was repaired still doesn't come out. It comes after a restart.
   - *In Rust,* the reader catches a panic that gives way to a sign. The program doesn't meet it, and it leaves nothing behind that a later read would fail on. In a program that is built to abort on a panic, none of this applies.
4. **This compares how requests have ended, and doesn't change how one request ends.** So if a lack of memory has ended a request, and the strategy then fails as it hears of that, this request has ended with the lack of memory (0130, point 13). What older records leave without effect on the read stays so as well. Examples are what comes of a try that Spruit has given up, a lack of memory as Spruit tells the hub that a receiver is closed (0137, points 1 and 3), and a failure of `Ended` that only shows in telemetry ([0132](0132-when-a-fault-stops-the-fetch-of-a-token.md), point 1). What a program's cancellation does stays too: it changes nothing in this order.
5. **A gap item that is due comes out before whichever error ends the read.** It is due if every check that the rules ask for before it has been made (0183, point 3; 0141, point 2), and nothing that has to come out first stands in front of it any more.
   - If memory runs out for the events in front of it, it doesn't come out.
   - If the rules let an item come out only together with the event behind it, as at a jump in a live read ([0163](0163-events-that-the-hub-removes-under-a-live-read.md), point 5), it comes with that event or not at all.
   - *For example,* a gap item is due, then event 12, and then an event with the number 10. If memory runs out for 12, the gap item comes out, and then the error for the number that doesn't rise.
6. **While a live read looks into the files for its lost place** (0186), its gap item for that isn't due. If the read ends before the look is over, the item doesn't come, and point 1 says which error does. It makes no difference why the reader looks: after a break, a jump, a silence or a stalled link. An item `position-mismatch` never waits for such a look: if the hub has another event under the last one's number, the item comes out without one.
7. **Good events of a block that is being read don't come out if memory runs out for it** ([0074](0074-the-plain-read-of-a-file-in-memory.md), point 4; 0130, point 16). The reader also copies the first event of a read to make the checkpoint for a resume at that event. If memory runs out for that copy, it counts as the same moment.
8. **Each failure that the program doesn't get shows in Spruit's telemetry,** as 0132, point 9, has it: with a log entry by its kind, and with a count. The entry has no offset, and no text of the hub, of storage, of an exception or of a panic.

**Two limits:**

- **If there is no memory even to give what should come,** the lack of memory comes out.
- **What counts as a lack of memory is as before.** In .NET, an exception of the strategy that holds a lack of memory inside it counts as one (0130, point 13), looked into as [0148](0148-when-memory-runs-out-while-a-hubs-token-is-fetched.md), point 2, says. In Rust, all this is about memory that Spruit itself asks for. Elsewhere, an allocation that fails ends the process.

**What stays as it is:** the search for a new start behind a file that can't be used. The program gets the file's error, whatever ends that search (0130, point 12).

## Consequences

- **A sign of another history isn't lost behind another failure** that happens in the same moment.
- **A program can hear of its broken strategy one read later.** A strategy that is broken mostly fails again. But one that fails only once is never heard of.
- **A program can hear of a lack of memory alone although another error was waiting.** Mostly, the next read meets that error again. Sometimes it has gone by then, and the program never hears of it: a file that had changed is listed anew, or a live event that couldn't be used stands in the files in a sound form.
- **Point 8 isn't met yet:** neither library has this telemetry. Until then, a failure that gives way shows nowhere, whether it is the strategy's, a lack of memory or a mistake of Spruit's own. It has to work before the first release that can read from storage or from a hub, as 0132, point 9, has it.
- **A restart knows less than the read that has ended.** It no longer knows the hub's next event, nor the events that the read had remembered. *For example,* the program has had 100. A file holds 100, 101 and 103, and the hub's next event was 102. The read would have gone on in the files and reported 102 as missing. If memory runs out during the look, the restart passes 102 without a sign, since a jump inside a file gives none. Every end of a read has that price, whatever its cause.
- **The specification changes with this record,** in ITEM-18, ITEM-21, ITEM-22, ITEM-24 and ITEM-25. No shared case shows it, since none of their steps makes memory run out or a strategy fail. Each language has tests of its own. In .NET, a test can't bring about a lack of memory in every moment.

## Alternatives considered

- **The strategy's failure goes before every sign.** A mistake in the program would show at once, as 0183 had it beside a number that doesn't rise. But a broken strategy mostly fails again, and a sign can stay away for good. Then events are missed in silence.
- **The strategy's failure goes before a number that doesn't rise, and after a refused place.** Less would change. But two signs of the same kind would have two orders, and the reader would have to remember which failure came first.
- **The lack of memory always goes first.** It is one rule without exceptions. But a broken strategy would stay hidden, a sign could be lost, and a read would have another order than each of its requests.
- **Every other error goes before the lack of memory.** The program would hear why the read had to end in any case. But the lack of memory would show nowhere but in telemetry, and after `position-mismatch`, a read of files and hub would differ from one of files only.
- **Let an error give way only if the next read is sure to meet it again.** That sounds safest. But it can be said of hardly any error, since files and hub change in between.
- **Count a failure of the strategy from the moment when it happens,** and not only once the reader has taken it. It is stricter. But each layer below the reader would need a look of its own, and there, hardly anything that needs memory happens in between.
- **Give the gap item for a lost place if memory runs out during the look.** The program would hear of a possible loss at once. But the item can be untrue, since the files may hold everything.
