# 0050. A read of the events alone, beside the combined one

> *The combined stream stays: event batches, watermarks, mode changes and gaps, in one order. Beside it, Spruit offers a read that gives only the event batches. A program that uses it must supply a function, and that function receives each gap in its place. It is the same in C#, Rust and F#,
> and ordinary code over the combined stream.*

- **Status:** Accepted
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** none; it relates to [#109](https://github.com/pcshrosbree/spruit/issues/109)

## Context

The planned read of a partition or a group gives one combined stream, with four kinds of item: event batches, watermarks, mode changes and gaps ([invariant 9](../design/invariants.md)). Many programs want only the events. With that read alone, such a program has to tell the kinds
apart itself. A wildcard or a filter can then drop the gaps, and events may be missing without a word.

**[Invariant 7](../design/invariants.md) sets the limit.** Gaps are never silent: the consumer receives a gap item, with its bounds and its reason.

**What a trial showed.** Small programs in C#, F# and Rust read a simulated partition, with one gap between two batches:

- **A filter for the batches hid the gap.** The C# program got both batches, and nothing told it of the gap between them.
- **A read of the events that hands the gap to a function** kept it in its place, in all three languages.
- **One reader split into two separate streams,** tried in C# with a queue of one place for each, went wrong in both ways of reading. When the program read only the events, they stopped coming, because the other queue was full. With a loop for each stream, the gap was handled before the events in front of
  it in one run, and after the events behind it in another.

No trial used a group.

## Decision

1. **The combined read stays as it is,** for a partition and for a group.
2. **Beside it there is a read of the events alone,** for both, in C#, Rust and F#. It gives the event batches of the combined stream, unchanged and in order, each with its checkpoint.
3. **The program must supply a function for gaps.** There is no form without it. The function receives the gap item itself.
4. **The function runs exactly where the combined stream gives the gap, and the read waits for it** before it goes on. It runs only while the program is asking for the next batch, so a loop that finishes each batch before it asks again never overlaps with it. That can also be before the first
   batch, just before an error, or when no further batch comes.
5. **The function gets only gaps.** The read leaves out mode changes and watermarks, which a program may ignore.
6. **It is ordinary code over the combined stream.** The reader and the specification do not change.
7. **The reader's errors are those of the combined stream,** and so is a cancellation. In F#, [decision 0049](0049-errors-in-the-fsharp-package.md) holds for this read too.

**There is no read of the other items alone,** and no way to split one reader into two streams.

**A group needs nothing more.** A gap item there names its partition's source, so one function serves all partitions. It must expect the reason `source-stalled` as well: the group has passed over a partition, whose events can still come ([MERGE-20](../../spec/merge.md#stall-policy)).

## Consequences

- **A program that wants only events keeps an ordinary loop,** and cannot overlook that gaps exist. It can still supply a function that does nothing. That is then its own choice, and visible in its code.
- **A gap has to be dealt with before a later checkpoint is saved,** as with the combined stream. After a restart from that checkpoint, the gap may not be reported again.
- **The function slows the reader** while it runs, as the loop does ([invariant 13](../design/invariants.md)).
- **In .NET, an exception of the function ends the read.** It comes out where the program asks for the next batch. If the reader's own error would have come next, the program does not see that one.
- **In F#, the helper of decision 0049 can take the function's exception for the reader's,** because the function runs inside the stream. The trial's helper did so with an `IOException`. That is the limit that 0049 names, and how the package recognises a lost connection is still open there.
- **In F#, the read is written by hand.** Built with `taskSeq { for … }` or `TaskSeq.choose` over the combined stream, it would turn a failure or a cancellation that comes after a wait into an `AggregateException`, as 0049 describes for `FSharp.Control.TaskSeq` 1.1.1. Its tests need a failure and
  a cancellation that come after a wait. In the trial, an `IOException` raised at once was not wrapped, so that case alone would not show the fault.
- **It is one more function to document and test,** in each language.

## Still open

- **All names.**
- **How the function stops the read.** In C# and F# it can raise an exception. The Rust function in the trial could not stop it.
- **What the adapters for Rx, Trill and Arrow do with a gap.** They start from the combined stream.
- **Notices about what the reader is doing,** such as a live link that is up, stay with [#109](https://github.com/pcshrosbree/spruit/issues/109). They are none of the four kinds of item.

## Alternatives considered

### What the events read could do with a gap instead

- **Drop it.** The consumer would not receive it. That breaks invariant 7, even if the documentation says so.
- **End with an error in its place.** That breaks the invariant too, since the program does not get the gap item. And after a restart the reader can meet the same gap and stop again.
- **Hand mode changes and watermarks to the function as well.** A wildcard meant for those two could then swallow gaps, which is the fault that this read is there to avoid.

### The combined read alone

F# warns about a kind of item that a `match` forgets. Rust refuses to compile it, if the public enum is a closed one, which is still open. But a wildcard or a filter hides gaps in both, and C# does not check such a `switch`.

### A call with two handlers, one for batches and one for gaps

Either handler could stop the read, and their errors would stay apart from the reader's. But the program would have no loop of its own. In F#, the helper of decision 0049 with a `match` in its handler comes close to it already.

### Also a read of the other items alone

It costs as much as a full read, since the reader finds gaps and mode changes by reading the events. It has no batches, and so no checkpoints. A program that wants to watch a reader has its [telemetry](../design/telemetry.md).

### One reader split into two streams

The trial showed both faults. A longer queue can still fill, and invariant 13 forbids one without a limit. Two separate reads of one partition do not replace it: each switches between files and the hub at its own moments, so the mode changes and gaps of one need not be those of the other.

## References

- [Decision 0008](0008-pull-based-primary-api.md): the pull-based stream of items.
- [Decision 0031](0031-a-gap-item-waits-in-its-place.md): a gap item keeps its place in a merged stream, and can wait there.
- [A sketch of the public API](../design/api.md#read-only-the-events): how the read looks in code.
