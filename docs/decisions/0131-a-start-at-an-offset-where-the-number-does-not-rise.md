# 0131. A start at an offset where the number does not rise

> *A read that starts at an offset begins with the event that has it. That holds also if this event's number is equal to or lower than that of the event before it in the file, which is a fault. The reader leaves out that one comparison. The program gets no sign of the fault.*

- **Status:** Accepted
- **Date:** 2026-12-28
- **Deciders:** Peter Shrosbree
- **Adds to:** [0055](0055-where-a-read-can-start.md) (point 10) and [0119](0119-a-start-at-an-offset-can-carry-the-number.md) (point 5)
- **Supersedes in part,** only for the comparison of the event at the given offset with the one before it: [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 10, that the ordinary rules hold from the first event that is due)
- **Issue:** none

## Context

**The numbers of the events in a file have to rise.** If one does not, a read ends there with the error `sequence-number-not-rising` ([CAP-3](../../spec/capture-file.md#reading)).

*For example,* a file holds the events 3, 5, 4 and 6. A read from the beginning gives 3 and 5, and ends with the error at 4. Now a program starts at the offset of 4.

**The records can be read in two ways here:**

- *The read begins with 4.* `AtOffset` "delivers the event that was found" (0055, point 10), and "for an offset, only the offsets count" (0070, point 10).
- *It ends with the error.* "From the first event that is due, the ordinary rules hold" (0070, point 10), and one of them is that the numbers rise.

## Decision

1. **A read that starts at an offset begins with the event that has it, also if its number does not rise.** The reader does not compare this event with the one before it in the file. It makes no difference whether the start carries the number too (0119).
2. **For a start *after* an offset, the reader compares the next event with the one that has the offset,** as before (0055, point 10). A start after the offset of 4 gives 6. A start after the offset of 5 ends with the error at 4.
3. **Behind the first event that comes out, each event is compared with the one before it,** as always. A read that starts at the offset of 4 compares 6 with 4.

## Consequences

- **A program that knows the offset of 4 can read 4 and go on behind the fault.** A start at the *number* 4 does not do that: it begins with 5, the first event with that number or a greater one, and then ends with the error.
- **The program gets no sign that the number did not rise where it starts.** In the example, it gets 4 and 6. Nothing in that read says that 5 stands before them in the file. A read from the beginning ends with the error at 4.
- **Both libraries do this already.** We tried it once in each, on the same files.
- **The specification says it** in ITEM-19, and a shared case shows it.

## Alternatives considered

- **End the read with the error at 4.** The reader has seen both 5 and 4, and the program would hear of the fault also if it starts at 4. But no start would give 4 from this file, although the event itself is sound. And the same start gives 4 if the hub still has it, since the hub gives the reader nothing from before the start.
- **Begin with 4 only if the start carries the number too.** The program has then said that it means this event and no other. But two starts at the same offset would give different results. Record 0119, point 5, says that once the event is found, all is as at a start without a number.
