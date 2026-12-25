# 0071. A step in the numbers between two files is a possible gap

> *If a Capture file is missing, nothing in the files says so. But sequence numbers always rise. If the next file begins with exactly the last number plus one, there is no room for another event in between, so no event is missing there. If it begins with a higher number, the reader cannot tell a missing file from a number that the hub skipped. The stream then gets a gap item, unless one already covers the break. The step itself does not end the read.*

- **Status:** Superseded in part by [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** points 1 to 3 of [decision 0028](0028-what-sequence-numbers-may-be-used-for.md), for two Capture files that follow each other
- **Issue:** [#21](https://github.com/pcshrosbree/spruit/issues/21)

## Context

Between two Capture files there is nothing to overlap, so the reader cannot check there as it does when it changes between the files and the hub. A file can be missing all the same: somebody deleted it, or [Capture was turned off and on again](../design/known-limitations.md#the-capture-stall).

**The names of the files do not show it.** By default, Capture writes an empty file for a window without events. A hub can also be set to leave such files out (`skipEmptyArchives`). Then a window without a file can mean that nothing was sent, or that the file is gone. The files do not say which setting the hub has.

**Until now, the design had only a warning** if the numbers jump by more than a set threshold ([invariant 6](../design/invariants.md)), in a log and not in the stream. [Invariant 7](../design/invariants.md) says that gaps are never silent. Between files, that did not hold.

**Numbers can also skip with nothing missing.** This has been seen in production, very rarely ([Platform facts](../design/platform-facts.md#observed-behaviour-not-in-the-documentation)). In [our own runs](../../spikes/results/spike-c.md) it did not happen between two files ("From one Capture file to the next" on that page). That says only what a few small hubs did, and nothing here relies on it.

## Decision

1. **Between two files that hold events and follow each other in a read, the reader compares two numbers:** that of the last event in the earlier file, and that of the first event in the later one. Files without events between them are passed over.

   | The later file begins with | What it shows | What the reader does |
   | --- | --- | --- |
   | The last number plus one | No event is missing between them, since numbers rise by at least one | Goes on |
   | A higher number | Events may be missing, or the hub skipped a number. The files cannot tell which | Gives a gap item. The step itself does not end the read |
   | The same number or a lower one | These files do not belong in this order, or are damaged | Ends the read with the error for a number that does not rise |

2. **The gap item has a reason of its own,** `archive-continuity-unproven`. It says that events are *possibly* missing, and never that they are lost. Its bounds are the two events that were compared. If the time of the later one cannot be used, that side is empty, and the error for that event follows ([decision 0070](0070-a-file-that-cannot-be-read-ends-the-read.md), point 6). So a program can go on at this reason, and stop at others.
3. **One break, one gap item.** If a gap item already covers the break, there is no second one. Otherwise, if the read is about to pass an event in it that the hub had named and that the reader remembers, the reason is `known-event-missing`. Another event under the same number ([decision 0062](0062-another-event-under-the-same-number.md)) is a matter of its own and covers no other break.
4. **The comparison begins with the first event from the files that is due,** or with the event right after which the read goes on in the files, once the reader has found it there. That can be the event of a checkpoint, the one with the offset of a start, the last live event after a return to the files, or for a start at the newest event of a read of files only, the last event of the files, if its number, offset and time can be used. What a search for a start passes over is not compared.
5. **Only this check uses the step.** Inside a file and in a live read, a step larger than one is an ordinary hole, with no item, no error and no warning. How large the step is does not matter, also between files: two and two thousand give the same item. No number of events may be worked out from it.
6. **The threshold of invariant 6 goes,** with its warning, its counter and its setting. Telemetry reports the gap item, as it does every other.
7. **Invariants 3 and 6 are changed to say this.** Invariant 7 stays as it is, and now holds between files too.
8. **This answers what earlier records left open** about a hole in the files: [0019](0019-event-fidelity-across-capture-and-the-hub.md) and [0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md) for a hole behind the reference. What the consequences of [0053](0053-which-source-a-read-uses.md) and [0063](0063-a-hub-without-capture.md) and point 7 of [0067](0067-the-readers-set-times.md) say about a hole that the reader does not notice no longer holds between two files that it reads. If a switch to the hub is given up because a new file has come ([0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md)), the switch gives no gap item, but the step to that file is compared as usual.

## Consequences

- **A stretch of events that is missing between two files is noticed,** with any setting for empty files, if the read has an event on each side of it. The cause can be a deleted file, a time when Capture was off, or a file that was cut off exactly between two blocks. The reader cannot tell which.
- **There can be false alarms.** If the hub skips a number just between two files, every read of that place gives the gap item, and a program that stops at each gap stops there each time. How often that happens on a busy hub is not known. A program can go on at this one reason. It is still told each time, and can write it down.
- **Nothing shows what is missing before the event with which the comparison begins, or after the last file.** A job over old files that ends normally does not prove that the files are all there. The documentation has to say so.
- **The rule needs both files to be of one history of the partition.** If a hub was deleted and made again under the same name, a step of one proves nothing.
- **The specification changes:** ITEM-18 gets the reason, and ITEM-1, ITEM-19, ITEM-20, ITEM-22 and CAP-3 are brought up to date. Two shared test cases, which show that a hole inside a file gives nothing, will come later, with the shared cases for one file. Cases with several files come with the next part of [#19](https://github.com/pcshrosbree/spruit/issues/19).

**Not settled here:**

- **Asking the hub first.** If a read may use the hub, and the hub still holds the last event before the step, an overlap there could show whether anything is missing, and could bring it. Whether the reader does that is open. A read of files only has no such way.
- **Files whose numbers overlap, in a search for a start.** The search does not notice it. A read that goes from one such file to the next ends with the error of point 1.

## Alternatives considered

- **Keep it out of the stream, and warn in the log at every step larger than one.** Invariant 3 would stay, and invariant 6 would lose its threshold. There would be no false alarm in the stream. But a program that reads the stream would not learn that a day of events may be missing, and invariant 7 would not hold between files.
- **Give a gap item only above a threshold.** Fewer false alarms. But a small step can be a missing file, and a large one a skip. Every threshold would be a guess.
- **Let the program say that its hub writes empty files, and check that each window has one.** A program does not always know. The files of a hub that leaves them out could not be read. And a window can also end early, by its size: how the names look then has not been seen in our runs.

## References

- [Stream items](../../spec/stream-items.md#gap-items): what a gap item holds, and its other reasons.
- [Decision 0070](0070-a-file-that-cannot-be-read-ends-the-read.md): a file that is there and cannot be read.
