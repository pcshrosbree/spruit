# What Spruit promises about delivery

> *After a restart, Spruit is to go on from the last stored checkpoint, and to report the breaks that its checks notice. Events can come again, and some losses can go unnoticed. This page says which, and what your part is.*

> **Status:** Spruit has no public way yet to read a partition, so this page describes the design. A program can read [one Capture file](#one-capture-file) today. More is built inside, and [the roadmap lists it](../../../../ROADMAP.md#where-to-start).

*Capture* is the part of Event Hubs that writes events to files in storage. A *checkpoint* is a saved place in a partition to go on from. A *gap item* is an entry in the stream that says: something may be missing here. A *forced promotion* makes a hub's second region the main one without waiting until all events are copied.

## The promise

These are the words of [decision 0105](../../../decisions/0105-what-spruit-promises-about-delivery.md):

1. **Limits:** the promise is for each partition by itself, and for one unbroken history of it. A forced promotion that loses events ends it, and so does making the hub again under the same name.
2. **At least once:** after a restart, Spruit goes on from the last checkpoint that was stored. Events since then can come again.
3. **Order:** within one read of a partition, the sequence numbers only rise, so no number comes twice.
4. **Breaks:** if Spruit's checks can't establish that the stream is unbroken where it goes on, it says so once, with a gap item, or it ends the read with an error.
5. **What it can't notice:** events missing before the place where a first read starts, or behind the last file if the hub hasn't named a later one. A jump in the numbers inside a file or the live stream says nothing by itself. A new history can also go unnoticed.
6. **What it doesn't deliver:** events that it can't find where it reads. A read of files only doesn't take events from the hub, a file that appears too late is left out, and if the hub stays silent too long, Spruit can skip events that the hub still has.
7. **Your part, saving:** let a checkpoint be saved only when the work for every event up to it is safe. Otherwise a restart can pass over events without a report.
8. **Your part, repeats and gaps:** make your work safe to repeat. Don't recognise a repeat by the number alone: a sender can store an event twice, under two numbers. Deal with a gap before you save a later checkpoint.

**Since then,** [decision 0163](../../../decisions/0163-events-that-the-hub-removes-under-a-live-read.md) adds to point 5: at a jump in the numbers of a live read, the reader normally asks the hub what it still holds. If the hub has lost the reader's place, the reader normally goes back to the files if it may use them, if they can go on from that place, and if their next event has no higher number than the hub's ([decision 0194](../../../decisions/0194-the-hubs-next-event-can-come-before-the-one-in-the-files.md)). If it goes on in the hub without knowing that nothing is missing, a gap item says that events may be missing. Without a later event there is no jump.

**After a silence,** the reader looks for a later event ([decision 0166](../../../decisions/0166-when-a-live-read-hears-nothing.md)): in the files if it may use them, and in the hub if they show none. If the hub names a later event, and a new receiver brings nothing within a set time, a gap item says that events may be missing. That one item covers everything up to the next event. There is none for the silence if the read goes on from its place in the files.

## At least once, at most once, exactly once

| | What it means | Do you get it? |
| --- | --- | --- |
| At least once | Events can come twice, and none is passed over | From the last stored checkpoint on, with the limits above, and only if you do your part |
| At most once | Events can be passed over, and none comes twice | No. A checkpoint that is saved too early can lose work, and other events can still come twice |
| Exactly once | Each event counts once | No. You can see to it that a repeat has no second effect. That every event arrived is another matter |

Event Hubs itself [delivers at least once](https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load#checkpoint), and Microsoft too advises to make the work safe to repeat.

## How a checkpoint can be saved too early

- **With a handler,** Spruit saves after the handler has finished without an error. If the handler only puts the work into a queue in memory, it has finished, and the work isn't done. If that checkpoint is stored and the program then crashes, the work is lost, and nothing reports it.
- **With a loop of your own,** you save. If you save first and work afterwards, the same can happen.

So before the handler returns, or before you save, make sure that a crash can't lose the result, or can't lose what you need to finish the work later. If a save ends without an answer, the checkpoint may have been stored or not: be ready for the same events again.

The calls for this aren't built yet. The design shows [a handler and a loop](../../../design/api.md#run-a-plan) in C# and Rust, and says [what a run promises](../../../design/api.md#what-a-run-promises).

## What can come twice

- **Events since the last stored checkpoint,** after a restart.
- **Events of a partition that changes hands.** The old and the new copy of your service can work on the same events at the same time.
- **Events that a sender has sent twice.** The hub can store both, under two numbers.

[Act on events safely](../samples/act-safely.md) shows how to recognise a repeat by a key of the sender or of your business, and how to keep an action from being done twice.

## What can be missing

| Missing events | Does Spruit tell you? |
| --- | --- |
| Where Spruit goes on after a switch or a restart | Yes, if its checks can't establish that nothing is missing: with a gap item or an error |
| Between two Capture files | Yes, if the read has an event on each side and the number rises by more than one. It can be a false alarm, since a hub can skip numbers |
| Before the place where a first read starts | No. But if you ask for a sequence number that is older than all that is left, there is a gap item, or the read ends with an error |
| Behind the last file, in a read of files only that waits for more | Only if it may ask the hub, and the hub names a later event |
| Behind the last file, in a read of files and hub | Normally, with a gap item, if no file brings an event for a set time and the hub names a later event that it no longer gives ([decision 0192](../../../decisions/0192-the-reader-asks-the-hub-if-a-check-brings-nothing.md)). If the hub gives neither a useful answer nor a later event, nothing says so |
| Behind the last file, in a read that ends when it has caught up | No. It ends normally, also if Capture has stopped |
| Inside a file | A jump in the numbers alone gives no gap item. But Spruit normally tells you if it passes over an event that it remembers from the hub |
| Between two live events | At a jump in the numbers, Spruit normally asks the hub. If the hub has lost the reader's place, there is a gap item, unless the read goes on from that place in the files. If no answer helps, there is a gap item, and the read goes on live |
| After the last live event that you got, as long as no further one comes | After a silence, with a gap item, if the hub names a later event that it no longer gives. There is none for the silence if the read goes on from its place in the files. If the hub gives no answer, or an old one that still names your last event, nothing says so. In a read from the oldest event, silence alone brings no gap item before the first event ([the cases that are left](../../../design/known-limitations.md#retention-is-not-an-exact-age)) |

**A read without a gap item doesn't prove that all is there.** If you need to be sure, find out from elsewhere which events there should be.

**Before a partition's read has given its first event,** its checkpoint may hold a rule, such as "start at the earliest event". If it holds one and you change which sources Spruit reads, the first event can be another one, and no gap item says so ([decision 0063](../../../decisions/0063-a-hub-without-capture.md)).

### What to do at a gap

- **Save a record of the gap when it comes,** even if you stop there. After a restart, it may not be reported again. Spruit's function for gaps has to return at once. If saving takes time, read every item in a loop of your own.
- **Read the reason.** Most reasons say that events *may* be missing. With `known-event-missing`, Spruit is about to pass over an event that it knows of. With `source-stalled`, in a merged stream, a partition was passed over, and its events can still come.
- **Don't count missing events from the numbers.** The numbers have holes even if nothing is missing.
- **Mark or hold back each result that the gap can affect** before you save a later checkpoint. A dashboard can go on with a mark. An invoice may have to wait.

### A gap item with nothing known to be missing

An *offset* names a place in a partition, as the sequence number does. In [our run with two regions](../../../../spikes/results/geo-replication-run.md), the same event had one offset in Capture's files and another on the hub. If Spruit looks for an event and finds one with the same number and time and another offset, it is probably the same. When Spruit goes on by such a match, the gap item has the reason `position-unproven` ([decision 0098](../../../decisions/0098-when-only-the-offset-differs.md)).

- **Nothing is known to be missing.** With a second region, such an item can come when Spruit switches between files and hub, or when it restarts from a checkpoint that names an event. The second can happen even in a read of files only.
- **The match can be wrong.** Then Spruit can pass over an event. So `MayHaveMissingEvents` is true for this reason too. If you need to be sure, see [If you have to know which event is which](#if-you-have-to-know-which-event-is-which).
- **A program that stops at every gap stops here as well.** To go on, give Spruit a function that lets this one reason pass. Do that only if your program can live with this doubt.

## Which hub, and which read

| | How far back it reaches |
| --- | --- |
| A hub with Capture, files and live | To the earliest event that the files or the hub still have |
| A hub with Capture, files only | To the earliest event in the files, even if the hub has older ones |
| A hub without Capture | To the earliest event that the hub still has |

- **Capture starts when it is switched on,** and [doesn't fetch what came before](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview#how-event-hubs-capture-works).
- **Capture can miss events.** We found no page on which Microsoft promises that it writes every one. In our experiments, one value of each of three rare types [stopped it for a partition](../../../design/known-limitations.md#the-capture-stall). What it doesn't write is lost once the hub no longer keeps it.

## Damaged files

These are outside the promise.

- **If a read needs a damaged file, the good events before the fault normally come first,** and then the read ends with an error. A block that can't be decoded gives nothing.
- **A merged stream can end before it has given you all of these good events.** If the partition's own read delivered any events, the error gives the number of the last one, and you may never have had that event. So go on from your checkpoint, and not from that number.
- **A restart can sometimes do without the damaged file.** If you allow it to go on although events may be missing, there is a gap item, and good events in that file can be lost too ([the rules](../../../design/api.md#a-file-that-cannot-be-read)).
- **Some damage doesn't show.** A file that was cut off exactly between two blocks looks whole. A block has no checksum, so an event can be damaged and still look right.

What you can do:

- **Put a sound copy in its place.** That is the best way. Compare the copy's length with the original's.
- **Start a new read behind the file.** The error gives a number for that if Spruit finds one. It works for a read of one partition, and not for a group or a plan. You give up every event before that number that you haven't had, and nothing reports them.
- **If the hub still has the events,** a separate live read can fetch them. Whether Spruit will do that by itself is open ([#114](https://github.com/pcshrosbree/spruit/issues/114)).

### One Capture file

This is built: Spruit reads one Capture file from a disk or from memory. Such a read has no gap items and no place to go on from. Each new read begins at the first event, so a sound copy gives you the good events again. See [Keep the good events of a damaged file](../samples/keep-good-events.md).

## If a hub moves to its second region

**Microsoft documents this** ([geo-replication](https://learn.microsoft.com/azure/event-hubs/geo-replication#checkpointing-and-offset-management)):

- With synchronous replication, a promotion loses no data. With asynchronous replication, it can ([Microsoft says so](https://learn.microsoft.com/azure/event-hubs/geo-replication#replication-modes)).
- After a forced promotion that has lost data, Microsoft advises to go on from the last saved offset, and to be ready for events that come twice.
- The second region needs the store with your checkpoints too.

**We saw this in one run of our own,** with asynchronous replication ([the results](../../../../spikes/results/geo-replication-run.md)). Microsoft's page doesn't mention it:

- **After each of three forced promotions, new events got the numbers of lost ones.** So a number that you have had can stand for an event that you haven't.
- **After the first forced promotion, the hub refused offsets that were saved before the second region was added,** in all eight starts with such an offset. All eight starts with the same events' new offsets worked.
- **A start by the old number alone passed over new events,** without an error. So don't fall back to the number.
- **Our live readers had already received the lost events.** So your program can have acted on events that the hub no longer has.

A forced promotion that loses events ends the promise (point 1). What a live read does when a partition's history changes is for a later decision, which can change points 1 and 3 ([#15](https://github.com/pcshrosbree/spruit/issues/15)).

**If you make a hub again under the same name,** give Capture a new place for its files, and start without the old checkpoints. Don't start at an old sequence number or offset either, not even with both: the new hub can have other events there, and nothing would say so.

### If you have to know which event is which

When a hub has a second region, Spruit does its best to match events by the sequence number, the enqueued time and the offset. These three alone can't answer two questions with certainty:

- **Is this event in a file the same as that one from the hub?** If only the offsets differ, Spruit takes the two for [probably the same](#a-gap-item-with-nothing-known-to-be-missing). When it goes on by such a match, it says so with a gap item.
- **Can two different events have the same number and the same time?** After a forced promotion, a new event can have the number of a lost one. In our run, the times of two such events always differed. We found no page on which Microsoft promises that.

If your program has to be sure, let the sender write an identifier of its own into each event, and keep it the same when it sends that event again. Your program can then compare the identifiers. In [CloudEvents](https://cloudevents.io/), an open format for events, the fields `source` and `id` together are such an identifier. For the first release, we plan that Spruit writes an identifier and a counter into each event that it sends, and checks both when it reads. The format is that of CloudEvents ([decision 0125](../../../decisions/0125-spruit-can-send-events-and-number-them.md)). Programs can use Spruit to read these fields, and to make them for events that they send by themselves. You can also write an identifier of your own.

The promise on this page doesn't rest on such an identifier. Spruit can read one, but doesn't yet use it to match events.

## What the promise rests on

Some of it rests on what Microsoft documents, and some only on what we have seen. [What the invariants take for granted](../../../design/invariants.md#what-the-invariants-take-for-granted) lists the second kind, with what follows if one of these things fails.
