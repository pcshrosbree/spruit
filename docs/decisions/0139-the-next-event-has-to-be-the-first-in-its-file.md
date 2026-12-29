# 0139. The next event has to be the first in its file if the checkpoint's file can't be read

> *A read of files only goes on after a checkpoint's event, and the file with that event can't be read. If the next event has exactly the next number, the read simply goes on. This record says that this event also has to be the first in its file. The libraries do that already.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (point 2, and the sentence "All it takes is that the next event has the number c + 1" under Consequences), for a read of files only: that the read begins with that event wherever it stands in its file
- **Issue:** none

This is for a read of files only. No program can read files from storage with Spruit yet.

## Context

*C* is the checkpoint's event, and *c* is its number. A read is to go on after C, but the file with C is damaged or in the archive tier.

**Record 0076, point 2,** says: "If the next event has the number c + 1, the read begins with it, and there is no gap item." The files between don't matter, since nothing fits between c and c + 1.

**That holds within one history of a partition.** Files can hold two, for example after a hub was deleted and made again (0097). Then a file can begin with an older number and still hold c + 1. *For example,* C is event 5. The first file holds C and can't be read. The second one holds 2 and then 6. Within one history, C would stand between them, if Capture wrote it. So this 6 may belong to another history.

**[Invariant 5](../design/invariants.md) already asks for more** than record 0076: in a read of files only, "an event with exactly the next number always has to be the first in its blob". [ITEM-19](../../spec/stream-items.md#starts-and-resumes) says the same. Both came in with record 0097, which names this condition for a file that is gone, but not for one that can't be read. So no record says it for that case.

**When the two differ.** The search has gone past a file that can't be read, and it ends at c + 1 behind other events of the same file (ITEM-19). That takes two things:

- This file begins with a number below c, at a usable time later than C's. If the time isn't later, or can't be used, the file rules out the one that can't be read.
- No lower number that the search meets has both a usable offset and a time more than ten seconds after C's. Such an event shows another history.

Both are settled in 0097.

## Decision

**In a read of files only, record 0076, point 2, holds only if the event with the number c + 1 is also the first in its file.** If other events stand before it there, 0076, points 4 and 5, say what follows, as for a next event with another number: the read ends with the error of the file that can't be read. If the program has chosen that a read goes past such files, there is a gap item with the reason `file-unreadable` in the error's place, and c + 1 is the next event, by the usual rules. If a request for a later file has failed, Spruit first asks again, as [0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md) says. What comes then decides.

## Consequences

- **No code changes, and no shared case.** Both libraries do this already. Asking again comes with the code of 0134.
- **A program can get an error or a gap item although nothing is missing.** That is so if c + 1 does come right after C, and the lower number stands before it for a reason that we don't know.
- **Neither the error nor the gap item says that the history may have changed.** The error names the file that can't be read. The gap item gives the reason `file-unreadable` and the bounds of the possible break. A program that has chosen to go past such files can still get from one history into another, but hears of a possible gap there.

## Alternatives considered

- **Let the read go on with c + 1, as record 0076 has it by its letter.** A program would never hear of a gap that isn't one. But it wouldn't hear either that the event may come from another history, although its file begins with an older number. Invariant 5 and ITEM-19 would have to change, and both libraries.
