# 0074. The plain read of a file in memory is a loop that ends with the error

> *A program that has a Capture file as bytes reads it with a loop. The good events come out first. If the file has a fault, the loop then ends with the error of decision 0043, which gets three new kinds for an event that cannot be used and names the last event that came out. In .NET the loop gives events. In Rust it gives the file's blocks, since a block owns the memory of its events.*

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#30](https://github.com/pcshrosbree/spruit/issues/30)

## Context

[Decision 0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) gives a file in memory two ways to be read. One of them is a plain call, for code that only wants the events. [Decision 0069](0069-the-good-events-before-a-bad-one-are-delivered.md) says that the good events before a fault are delivered, and left open what form the plain call then has: one that returns a list, and raises an error in its place, would lose them.

## Decision

1. **The plain read is a loop that ends with the error.** The program gets the good events in the loop, then the error, and then nothing more.

   | | .NET | Rust |
   | --- | --- | --- |
   | The call | `CaptureFile.ReadEvents(bytes)` | `CaptureFile::open(&bytes)?.blocks()` |
   | One step of the loop | An `EventHubsEvent` | A `CaptureBlock`, whose `events()` are views of type `EventHubsEvent` |
   | The error | A `CaptureFormatException`, thrown by the loop | An `Err` in place of the next block |
   | A damaged header | Shows at the first step of the loop | Shows at `open` |

2. **A Rust block is one block of the Capture file that has events that come out.** It owns their memory, so a program can keep it after the file's bytes are gone. If an event in the block cannot be used, the block holds the good ones before it. A block without an event to give is passed over. Where a block ends has no meaning for a program, and both languages give the same events and the same error.
3. **The error is that of [decision 0043](0043-the-public-error-for-a-refused-capture-file.md),** with three new kinds: `SequenceNumberNotRising`, `EnqueuedTimeUnusable` and `OffsetUnusable`. For these it has the event's own sequence number, its place in its block, and where the block starts. For every fault in a file it has the number of the last event that came out, if there is one.
4. **In Rust the loop's error type is `ReadError`.** Its cases are the error for the file and a lack of memory, which is no fault of the file, and there can be more later. In .NET a lack of memory is the runtime's `OutOfMemoryException`. In both, nothing comes out of the block that was being read. A few small requests, for the decompressor's tables and for the error itself, are an exception in Rust: if there is no memory even for them, the process ends, since stable Rust offers no way around that.

## Consequences

- **A program that ends its loop at the error, as the examples do, cannot take a faulty file for a whole one.** In Rust it can still pass over the error by its own choice, for example with `flatten`; the documentation warns of that. A file that was cut off exactly between two blocks looks whole, as in every read.
- **Only one block's events have to be in memory at a time,** and in .NET the event that came out last. In .NET a second loop over the same result reads the file again, and in Rust a second call to `blocks` decodes the blocks again.
- **A call that collects everything loses the good events:** `ToList()` in .NET, and a collection into one `Result` in Rust. The documentation says so. A program that wants to keep them adds them to a list in the loop.
- **It is the first public read.** It has no options yet, for the decoder's limits or for an event's offset. Both can be added without breaking a program, and so can the read as stream items. Until the first release, every name can still change.

## Alternatives considered

- **A result that holds the events and the error.** A program that does not look at the error would take half a file for a whole one, and nothing would tell it. The whole file's events would be in memory at once.
- **A list, or an error that carries the good events.** A program would handle events in two places. Whoever keeps or logs the error would keep the events too.
- **An error type of its own for an event that cannot be used.** It would say that the file as such is sound. But a program that handles both faults would have to know two types, and what helps is the same: the file has to be mended or replaced.
