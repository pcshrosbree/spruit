# 0041. Nothing of a faulty block is delivered

> *A Capture file holds its events in blocks. When a normal read finds a fault in a block, or the block goes over a limit, it delivers no event of that block, and ends with an error after the events of the blocks before it.
> Some of the events held back may be sound. A block has no checksum, so nothing shows which.*

- **Status:** Superseded in part by [0075](0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md) and [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20)

## Context

A decoder reads a block's events one after the other. It can meet a fault after it has decoded some of them, or find only at the end of the block that something was wrong. The specification left open what becomes of the events decoded
so far ([CAP-3](../../spec/capture-file.md#reading)), and so did [decision 0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) for a file in memory.

- **A block has no checksum.** A changed byte can give a value that still looks valid, and the fault shows only later, or never.
- **A program acts on an event when it gets it.** It may have stored a wrong value before the error arrives.
- **Both decoders read a whole block** before they hand on its events, and so does the boundary at which [another decoder can take their place](../design/decoder-boundary.md).

## Decision

1. **A normal read delivers no event of a block in which it finds a fault, or that goes over a limit.** A normal read is any read that the specification describes today: a partition's, and that of one file in memory.
2. **The events of every block before it are delivered,** and then the read ends with an error that says where the fault is.
3. **The rule is the same for a decoder that replaces Spruit's.**
4. **This answers the point that decision 0039 left open** (its point 4). Decision 0039 stands.

## Consequences

- **Some sound events may be held back.** If the hub no longer has them, a normal read offers no way to get them.
- **No event of a block is delivered before the whole block has been read.** For a very large block a program waits longer for the first event, and the block's events have to fit in memory at once. The decoder's limits bound that. How
  large Capture's blocks can get is not documented; if they are ever so large that this hurts, this decision has to be looked at again.
- **Reading a faulty block again gives no event twice,** since none of it was delivered. That helps a user who raises a limit and resumes after the last event that they got.
- **It does not make sure that a delivered event is sound.** Damage that still looks valid can go unnoticed in any block.
- **Whether a gap item comes before the error** stays open for every read of the archive ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
- **Someone with a damaged file may still want what is left of it.** [#147](https://github.com/pcshrosbree/spruit/issues/147) plans a read of its own for that. It would keep doubtful events apart from good ones, and leave this rule as it is.

## Alternatives considered

### Deliver the events decoded before the fault

Most of them are probably sound, and a program would lose less. But some may not be, and the program could not tell. How many it gets would also depend on the order in which a decoder makes its checks: for some faults, such as bytes
after the last event, every event has been decoded by then.

### Deliver them, marked as doubtful

Every program would have to handle a kind of event that it almost never meets, and one that forgets to would treat a doubtful event as a good one. A separate read, chosen on purpose, does not have that problem (#147).

### Let the user choose, with an option on a normal read

The same handler would then get good or doubtful events depending on a setting made elsewhere.

## References

- [Decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md): which files are read, and the boundary for another decoder.
- [Decision 0040](0040-how-a-deflate-block-is-refused.md): how a compressed block is refused.
