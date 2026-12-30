# 0151. Only a file's first event rules out earlier files

> *A read can start at a sequence number although an earlier Capture file can't be read, if a later file rules the earlier one out. From now on, only the first event of the later file can do that. An event that stands behind a greater number in a damaged file no longer counts.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 10), at a start at a sequence number: that any event in a later file with the wanted number or a lower one rules out every earlier file, and shows that the start is not before everything that is held
- **Makes more exact:**
  - [0055](0055-where-a-read-can-start.md) (point 9) and [0097](0097-capture-files-can-hold-two-histories.md) (point 6): at a start at a sequence number, which event shows that the start isn't before everything that the files hold, or makes the read go by the later history;
  - [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (point 8) and [0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md) (points 2 and 4): which event makes a later file rule out earlier ones, at a start at a sequence number
- **Issue:** none

No program can read files from storage with Spruit yet.

## Context

**A start at sequence number N looks for the first event with N or a greater number.** If a file on the way can't be read, that event could be in it. Then the read ends with the file's error. But by record 0070, an event with N or a lower number in a later file "rules out" every earlier file. Then a failure in an earlier one doesn't end the read.

**By its words, any event of the later file can do that.** In a sound file that makes no difference: the numbers rise, so if one event has N or a lower number, the first one has too. But in a damaged file, the numbers can fall. *For example,* a read starts at number 11. The first file can't be read, and the second one holds 12 and then 10. By the words of 0070, the 10 rules out the first file.

**The specification has another rule since 25 December 2026.** It looks at the file's first event alone. Both libraries follow it. For a checkpoint's event in the files, the first event's number counts, too, and its time can count as well ([0097](0097-capture-files-can-hold-two-histories.md), point 2). For a start at a number, 0097, point 6, already says "begins" for two histories. No record makes that condition exclusive.

## Decision

At a start at a sequence number N:

1. **A file rules out every earlier file exactly when its first event is readable and numbered N or lower.** A later fall of the numbers in it still ends delivery.
2. **In the same way, only a first event shows that N isn't before everything that the files hold.** For files alone, subject to [0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md) (points 2 to 4), the gap item with the reason `start-unavailable` comes if the first search finds a number above N, and no readable first number at or below N. That is so even if the event then fails.

*In the example,* the read ends with the error of the first file, and gives no event. For "The file cannot be used", the error names 12 as a restart point if the reader can read its whole block and use event 12 (0070, points 2, 9 and 10). If the first file isn't there at all, the read gives the gap item and 12, and then ends at 10, whose number doesn't rise.

## Consequences

- **A fall in the numbers cannot make a file rule out earlier files. Only its first number counts.** In the example, the reader reports the first file's error. Under 0070 it would start at 12 without reporting that error.
- **The reader needs only the beginning of a later file** to know whether it rules out the earlier ones.
- **Neither the specification nor the libraries change.**

## Alternatives considered

- **Let any event count, as 0070 has it.** In the example, the read would give 12, and then end at 10. But it would say nothing of the first file, which can hold 11 and more. And only the end of a file shows that no lower number follows. So if an earlier file can't be read, or if the start lies before everything that the files hold, the reader would have to read later files whole. The second happens in sound partitions too.
