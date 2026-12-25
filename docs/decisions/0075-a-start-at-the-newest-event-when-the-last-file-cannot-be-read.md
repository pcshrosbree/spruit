# 0075. A start at the newest event when the last file cannot be read

> *A program that reads only files starts at the newest event, and the last file is in the archive tier or damaged. The read begins, since the program asked for nothing out of that file. It gets a gap item at once, because nobody can check whether an event is missing between that file and the next one.*

- **Status:** Superseded in part by [0079](0079-which-files-stay-settled-at-a-restart.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** for such a start, [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (points 1, 5 and 7) and [0041](0041-nothing-of-a-faulty-block-is-delivered.md) (point 2). It adds to the exception that [0040](0040-how-a-deflate-block-is-refused.md) makes, as 0076 does
- **Issue:** [#28](https://github.com/pcshrosbree/spruit/issues/28)

## Context

For a read of files only, *newest* means right after the last event in the files ([decision 0055](0055-where-a-read-can-start.md), point 5). The reader compares that event with the first one of the next file, so that a file missing between them is noticed (decision 0071, point 4). If the last event is in a file that cannot be read, the reader does not know it. [ITEM-19](../../spec/stream-items.md#starts-and-resumes) left open what follows, and proposed the error.

This can be ordinary, for the reasons that [decision 0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) gives: an account's storage rule can move the files of a quiet partition to the archive tier.

## Decision

1. **The read begins, with a gap item at once.** Its reason is `archive-unreadable`, and both bounds are `null`. Then the read waits for new files, or ends normally if it has an end.
2. **This holds if a file that cannot be read can hold the last event of the files:** one lies behind the last event that can be read, also as a damaged block in the same file, or no event can be read at all. Empty files may follow. *A file that cannot be read* means what it means in decision 0076, with the same exception for a compressed block that is also over a limit.
3. **The first event after that gets no second gap item,** whatever its number. The one at the start covers that step.
4. **A program need not choose this,** unlike a resume past such a file. It asked for nothing that the file can hold.
5. **Every other failure still ends the read:** a request that fails, a right that storage refuses, a limit that is exceeded, a schema or codec that the reader does not accept, and a file that has changed or gone since it was listed. Of the files that can hold the last event, one that has changed or gone gives the error, and if there is none, one with any other of these faults. Of several in the same group, it is the first in the order of the files.

## Consequences

- **The gap item comes at every such start,** also if nothing is missing. A program that stops at gap items stops there.
- **A run that keeps its progress cannot begin there, and fails.** That is unchanged: its first checkpoint needs the last event, with its number, offset and time ([decision 0066](0066-a-checkpoint-can-hold-a-start.md), point 4). An ordinary read begins, and offers no checkpoint before its first event. Files that cannot be read do not count as files that hold no event there, so the checkpoint is no start at the earliest event either.
- **The specification changes:** the terms, ITEM-15, ITEM-17, ITEM-18, ITEM-19 and ITEM-22. Shared cases show points 1, 2 and 5. Point 3 needs a read that waits for a later file, and no case has that yet.

**Not settled here:**

- **Whether the hub's answer could spare the gap item.** Its newest event can be one that is not in a file yet, so it does not show where the files end.

## Alternatives considered

- **End with the file's error.** The check would not be given up, and the program would hear clearly that a file is bad. But it could not begin until somebody brings the file back, or a later file has an event.
- **Begin, and say nothing.** Every other start at the newest event is quiet, and nothing that the program asked for is in the file. But if the first new file were lost, nobody would hear of it.
