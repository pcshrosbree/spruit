# 0197. The checkpoint in front of the first event

> *A program can keep its place before it has had an event. Until now, no record said how it learns that place. A reader now has a step in front of its first item, which gives the checkpoint. It waits only if the read is to begin right behind the newest event, since nobody knows that place before the hub or the files have named the event. This is for the readers inside the libraries. Whether a program gets a call of its own for it is decided with the public names.*

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Peter Shrosbree, by delegation
- **Adds to:** [0066](0066-a-checkpoint-can-hold-a-start.md) (points 4, 6 and 7), which says what this checkpoint holds, and that a program can get it before the first batch, but not how
- **Issue:** [#31](https://github.com/pcshrosbree/spruit/issues/31), one part of it

## Context

**Each batch gives the checkpoint after its last event.** In front of the first event there is no batch yet. By 0066, the checkpoint then holds one of three things: an event after which the read began, the first event itself once the reader has found it, or a start to make again.

**It matters most on a quiet partition.** *For example,* a program starts at the newest event, and the hub names 44. Nothing comes for an hour, and the program is stopped. If it has saved "after 44", the next read goes on there. If not, the next read begins at a later end, and the events in between are missed without a word.

**A reader learns the place only by working.** To begin behind the newest event, a read that uses the hub has to ask it first. If it does that only when the program asks for the first item, that call doesn't come back on a quiet partition. In Rust, the reader is also in use as long as the call waits, so the program can't ask it for anything else.

## Decision

This is for a read of one partition, from the files, from the hub or from both. The *first checkpoint* is the one that stands right in front of the first event.

1. **The reader has a step in front of its first item, which gives the first checkpoint** as it stands by then. What that is, 0066 and [ITEM-19](../../spec/stream-items.md#starts-and-resumes) say, and nothing here changes it.
2. **At a start at the newest event, the step waits until the place is known.**
   - *In a read that uses the hub,* it waits for the hub's answer. It is the question that this start asks anyway, with the same answer time, and the read then begins by that same answer. If none comes in time, or another try can't help, the read ends with the error that [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (point 20) has for it.
   - *In a read of files only,* it waits until the reader has found the end of the files. A failure on the way ends the read as it does without the step.
   - *If a read of files only finds no event in them,* the checkpoint is a start at the earliest one, as 0066 (point 4) has it. *If it can't name the last event for another reason,* the step says that there is no checkpoint, and the read begins all the same. That is so if a file that can hold that event can't be read ([0075](0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md)), or if the event's offset or time can't be used.
3. **At every other start, and at a resume, the step waits for nothing.** It gives the start as it was given, or the checkpoint with which the program resumes. It asks neither the hub nor storage for that.
4. **After the step, the reader tells the first checkpoint whenever it is asked, and never waits for that.** A later answer can differ from an earlier one, by the rules of 0066 (points 5 and 6). *For example,* a read starts after an offset. Until the reader has found the event with that offset, the checkpoint is the start as it was given. From then on it is *after* that event, also if nothing follows for an hour. Once the first event has been given, the answer stays what it was right in front of that event. So whoever gets the first batch can hold it back, and save the place in front of it first.
5. **The step changes nothing in the stream.** It gives no item. A gap item that is due at the start comes with the first request for an item. If nobody asks for the step, the first request for an item does its work. If somebody gives up waiting for it and the read isn't over by that, nothing is lost: the next request for the step or for an item goes on with the same question, in the time that is left. Where giving up ends the read, as a cancelled read in .NET does, it ends it here too.
6. **An error that keeps the step from finding the place goes to whoever waits for it,** and the read is over, as after an error at an item ([ITEM-21](../../spec/stream-items.md#what-is-not-an-item)). No item comes after it. If the place is known, the step gives it, and an error or a gap item that is due behind that comes with the first request for an item. *For example,* the hub names an event with the highest possible number, and the read has to end with an error at once ([0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md), point 1). The step still gives the checkpoint after that event. The first request for an item gets the error, and the reader doesn't open the hub for it.
7. **If the read ends before its first event,** with an error or without one, the first checkpoint stays as it was at that end. If the read had none by then, there is none.

## Consequences

- **A program that waits on a quiet partition can keep its place,** also at the newest event.
- **The hub gets no question more than before.**
- **At the other starts, the step says nothing new.** A program knows the start that it has given. As long as the reader hasn't found an event for it, a restart makes the start again, and can begin with a later event without a word. 0066 names that among its consequences.
- **Both libraries have to keep the start that they were given,** for every kind of start.
- **The specification gets the rule in [ITEM-19](../../spec/stream-items.md#starts-and-resumes).** The shared cases already say what the first checkpoint of each read is. Three new ones have a resume *at* an event in a read of files and hub: the files hold the event, only the hub does, or neither.

**Not settled here:**

- **Whether a program sees the step as a call of its own, what it is called, and what a program can see of a checkpoint.** That is decided with the public names.
- **Whether a run saves once more before the first batch.** When it has to save a first checkpoint, and what waits for that, is in 0066 (points 8 and 9), and stays. If that checkpoint holds a start to make again, the run could save a second one when the reader has found the first event, before the program gets it. Point 4 makes that possible.
- **The stored form of a checkpoint,** and whether it names its hub and partition.
- **A group of several partitions.** Each of its reads has its own first checkpoint. How the group puts them together comes with the merge.

## Alternatives considered

- **Only tell what is known, and never wait.** It needs no step. But at a start at the newest event, the answer is "none yet" until the program has asked for its first item. On a quiet partition, a program that stops meanwhile has no place to keep, which is what 0066 was written against.
- **An item of its own for the first checkpoint.** It needs no second way to ask. But every program would have a fifth kind of item to handle, and it isn't part of what the partition holds.
- **Give it with the first batch,** beside the one after it. Then it comes only with an event, and a quiet partition has none.
- **Wait at every start until the first event is found.** The checkpoint would then always name an event, or say that a gap item comes first. But on an empty partition, or at a time that lies ahead, the step would wait without an end.
