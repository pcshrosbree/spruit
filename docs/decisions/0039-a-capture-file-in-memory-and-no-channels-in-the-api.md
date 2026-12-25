# 0039. A Capture file in memory is read with a plain call or as a stream, and the API has no channels

> *A program that already holds a Capture file's bytes can read them in two ways: with a plain call, or asynchronously as the same type of item that a partition's stream gives, so that one handler serves both. The asynchronous read
> ends with the file, and its checkpoints cannot be used to resume a partition. Everything else is read asynchronously only. Inside, the reader passes data between its stages through bounded channels; no channel is part of the API.*

- **Status:** Superseded in part by [0068](0068-the-reader-is-built-part-by-part.md), [0080](0080-a-capture-file-is-read-from-a-local-disk.md) and [0082](0082-more-ways-to-read-one-capture-file.md)
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** none; it relates to [#30](https://github.com/pcshrosbree/spruit/issues/30)

## Context

[The sketch of the public API](../design/api.md) left two questions open.

**A file in memory.** A test, a tool, or a function that a storage event starts can hold a whole Capture file as bytes. Decoding them waits for nothing, so a plain call is possible. Reading from a hub, from storage or from a disk
can make a program wait, and is asynchronous ([decision 0008](0008-pull-based-primary-api.md)). But a program that has code for a partition's stream wants to use the same code on a file, and a plain call that gives events does not fit it.

**Channels.** They fit between the stages of the reader, where every buffer has to be bounded ([invariant 13](../design/invariants.md)). A program could also be given one to read from.

## Decision

1. **There are two ways to read a Capture file that is in memory,** both in the Event Hubs package of each language: a plain call that gives the file's events, and an asynchronous one with the shape of a normal read.
2. **Only memory has a plain call.** Reading from a hub, from storage or from a file on disk is asynchronous only.
3. **The asynchronous read yields stream items,** the type with the four cases of [invariant 9](../design/invariants.md). So one handler serves a partition and a file, and only the call that opens the source differs. Today a file's read that
   succeeds yields only event batches.
4. **It is the read of one file, and not of a partition.** The handler can be the same; what the stream promises is less:
   - **Its events** are the ones that the reader would give, with the same values, the same checks and the origin *archive*. Sequence numbers must rise, with holes allowed, and a missing or unusable offset or time stops the read.
   - **It ends when the file ends,** without an error. A partition's stream has no such end ([ITEM-21](../../spec/stream-items.md#what-is-not-an-item)), and that does not change. A sound file with an expected schema and no events gives nothing and ends. What an unexpected schema means in a file with no events is open
     ([#114](https://github.com/pcshrosbree/spruit/issues/114)).
   - **A read that succeeds yields no gap item and no mode change, and that says nothing about what is missing.** One file cannot show whether there are events before its first or after its last. A file that was cut off exactly between
     two blocks looks whole. A program that knows how long the file should be can compare.
   - **A fault in the file ends it with an error,** after the events of every block before the faulty one. Which events of the faulty block come first is open ([CAP-3](../../spec/capture-file.md#reading)). That includes a fault in the file's header: the program meets it in the stream, and not
     in the call before it. Whether a gap item comes before such an error is open for every read of the archive ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
   - **The merge time** counts from the file's first event. It can be earlier than in a read that started before the file.
5. **A checkpoint from a file cannot resume a partition.** Each batch has one, as the type asks, and Spruit can tell it from a partition's:
   - **A checkpoint says what kind of read it came from,** and a read refuses one from another kind, with an error, before it reads anything. The kinds here are the read of a partition and the read of one file. Whether an event came from the
     archive or from the hub is no such difference: a partition's checkpoint resumes in either, as before ([invariant 2](../design/invariants.md)).
   - **Spruit refuses a file's checkpoint in two places:** when a partition's read starts, and when Spruit itself writes a checkpoint, as the [coordinator](../design/coordination.md#checkpoints) does. It cannot stop a program from saving one over
     a partition's in a store of its own.
   - **The kind is part of the stored form from its first version,** because a program saves a checkpoint and hands it back after a restart. A reader that does not know a checkpoint's kind refuses it. The form itself stays open.
   - **The reason is a loss that nothing would report.** A resume looks for the saved event and compares its sequence number, offset and enqueued time ([decision 0029](0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md)).
     With a file's checkpoint that check could pass, although the events between the partition's last checkpoint and the file were never read. The file alone shows neither that, nor which hub and partition it came from.
   - **Nothing accepts a file's checkpoint today.** The read of a file has no start to choose, so it takes no checkpoint, a partition's included.
   - **[#112](https://github.com/pcshrosbree/spruit/issues/112) and [#119](https://github.com/pcshrosbree/spruit/issues/119) start from this rule.** Their decisions can allow more, such as going on from files to a hub.
6. **It takes one whole file.** Several files, other starts and a place in a group are #112's. Neither way of reading hands work to another thread: decoding a block keeps the caller's thread busy. In .NET the asynchronous
   read looks at a cancellation before each batch. In Rust it ends when the stream is dropped, and it need not give way to other tasks between batches.
7. **Inside the reader, stages are joined by bounded channels:** `System.Threading.Channels` in .NET and `tokio::sync::mpsc` in Rust. A channel counts items, so the reader also counts bytes against its memory budget.
8. **No channel is part of the API,** in either language. A program that wants one fills its own from the stream.
9. **Both languages offer all of this,** each in its own idiom.

This decides what there is, and no names. Both ways to read memory are built after the reader's own decoding step.

## Consequences

- **A program can be tried on a saved file,** with its own handler and without Azure. Such a test shows how it handles events. It does not show how it handles gaps, mode changes or a live hub, or how it resumes.
- **Two ways to read the same bytes** have to be documented, tested and kept.
- **The asynchronous read of memory costs something,** not measured yet, for nothing gained in waiting. It is there so that code fits.
- **A stream of items can now end without an error.** The program goes on after the loop, which it never does for a partition.
- **The same handler can process the events of both reads. One that also saves checkpoints** has to leave that step out for a file, or save a file's checkpoint in a separate place in a store of the program's own. Spruit itself refuses to write
  it. If a program's own store puts a file's over a partition's, the next resume fails and says why. The partition's
  earlier checkpoint is then lost, and with it perhaps the last place to resume from, but no event is passed over in silence.
- **[#112](https://github.com/pcshrosbree/spruit/issues/112) stays open:** reading a partition from files, with a hub or without one, where such a read starts, what it checks and what ends it. This record is about one file's bytes, and all of them are there.
- **[#119](https://github.com/pcshrosbree/spruit/issues/119) stays open too:** reading a folder, and writing files for tests. A test that loads one saved file itself needs neither.
- **The specification** gets a rule for the read of one file when it is built, with golden data and both implementations.
- **A program that is built around channels** writes a few lines to fill its own. A channel in the API can still be added later without breaking a program.

## Alternatives considered

### The asynchronous read gives events and not items

A program's code for single events could use it as it is, and nothing about it would suggest a partition's promises or a checkpoint. But a loop over items would need a second form for a file, or an adapter. To fit existing code is the reason
to have the asynchronous read at all. In Rust, an event is a view into its batch ([decision 0036](0036-who-owns-an-events-memory.md)), so a stream of single events would first have to say who owns them.

### Checkpoints from a file that a partition accepts

The position is real, and a hub or the archive may still hold the event. Then a resume could pass over events in silence, as point 5 says.

### Batches with no checkpoint, for a file only

No file's checkpoint could then be mistaken for a partition's, and code that ignores checkpoints would work unchanged. But if the shared type says that a checkpoint may be missing, every program that saves a partition's has to handle a case that
it never meets. If a file's batches have a type of their own, a handler for a partition does not fit them without an adapter.

### A type of its own for a file's checkpoint

A partition's read could then take only a partition's checkpoint, and the mix-up would not compile. If the batch and the item had the checkpoint's type as a parameter, a handler would fit both reads only if it were written for any such type. If they
kept one type, with a choice of two checkpoints in it, all code that saves or resumes would have to tell the two apart. Either way the type is lost when the checkpoint is stored, so the stored form would need the kind, and the reader its check, all the same.

### Only the plain call

It is the least to build and to keep. A program with asynchronous code for a partition would then need a second way through it for a file.

### A file in memory as a partition source

It could then also be read from a start position and join a group. But a source that ends changes how a merge ends ([MERGE-17](../../spec/merge.md#items-of-the-merged-stream)) and what a start means without a hub. Those are #112's
questions, and the read of one file does not need them.

### An object in the API that owns a channel

It would serve a program that is built around channels, and would stop the work behind the channel when it is disposed. It would also be a second way to read a partition, with rules of its own for cancelling, for queued items and for errors.

## References

- [A sketch of the public API](../design/api.md): how both look in code.
- [Decision 0008](0008-pull-based-primary-api.md): the pull-based stream of items.
- [Decision 0036](0036-who-owns-an-events-memory.md): who owns an event's memory, here too.
- [Decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md): which files are read, and the boundary for another decoder, which stays internal.
