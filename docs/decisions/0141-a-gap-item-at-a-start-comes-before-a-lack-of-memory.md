# 0141. A gap item at a start comes before a lack of memory

> *At the start of a read of files only, a gap item is due, and then memory runs out. The program still gets the gap item, and then the read ends with the lack of memory. That is the rule for the step between two files already.*

- **Status:** Superseded in part by [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to:** [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (point 16): the same for the start of a read of files only
- **Supersedes in part:** [0062](0062-another-event-under-the-same-number.md) (point 10), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (point 3) and [0097](0097-capture-files-can-hold-two-histories.md) (point 3), for a read of files only: that it ends with an error of its own after the gap item `position-mismatch`. If memory runs out between the two, it ends with the lack of memory
- **Issue:** none

This is for a read of files only. No program can read files from storage with Spruit yet.

## Context

**A gap item can be due at the start of a read.** *For example,* a read is to begin with event 5, and the files begin with 6. The gap item says that the start is missing. Then memory runs out while Spruit makes the first events for the program. Does it still get the gap item?

**Between two files, the gap item comes first** (0130, point 16). For the start of a read, no record says it.

## Decision

1. **If a gap item for the start of a read of files only is due, and memory runs out before the read goes on, the gap item still comes out.** Then the read ends with the lack of memory, with one exception: if a file's error is due behind the gap item, and memory runs out only while Spruit looks for a number at which a new read can start, that error follows the gap item, without such a number (0130, point 12). All this holds for each gap item that [ITEM-18](../../spec/stream-items.md#gap-items) and [ITEM-19](../../spec/stream-items.md#starts-and-resumes) ask for at such a start, whatever its reason.
2. **The gap item is due once the rules for the start have settled it,** after every check and every further request that they ask for ([0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md)). An event counts there only once its block has been decoded whole. If memory runs out before that, the lack of memory comes alone. If it is settled, and memory runs out before the reader has found the next event, the item's *next found* is `null`. *For example,* the reader has gone on by a probable match ([0098](0098-when-only-the-offset-differs.md)), and memory runs out for the block behind it.
3. **After `position-mismatch`, the lack of memory takes the place of the error that would follow.**
4. **In Rust, this holds where Spruit itself asks for the memory.** Elsewhere, an allocation that fails ends the process (0130, point 13).

A read that can also give out events from the hub gets its rule when it is built. A read of files only that merely asks the hub for its newest event (0076, point 3) belongs here.

## Consequences

- **A program that doesn't read again still hears that something may be missing.** One that does can hear of the same gap twice.
- **If memory runs out after `position-mismatch`,** the program knows of a disagreement with its checkpoint, but it doesn't get the details of the two events that the error would have named.
- **The specification follows** in ITEM-18 and ITEM-19, with the code.

## Alternatives considered

- **Give only the lack of memory.** A program that reads again wouldn't hear of the same gap twice. But a program that doesn't read again would never hear of the gap, and the start would have another rule than the step between two files.
