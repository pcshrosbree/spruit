# 0079. Which files stay settled at a restart, and three smaller points

> *Decisions 0075 and 0076 say how a read begins although a file cannot be read. In a few rare cases their words allowed two answers. This record chooses one for each case in a read of files only, and marks three questions for a read that also uses the hub as open. In none of these cases was an event lost without notice.*

- **Status:** Superseded in part by [0081](0081-several-capture-files-of-one-second.md) and [0130](0130-more-exact-rules-for-reading-files-from-storage.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0075](0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md) (point 1) and [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (points 3, 5, 7 and 9, and point 11 where a question is open below)
- **Issue:** [#27](https://github.com/pcshrosbree/spruit/issues/27) and [#28](https://github.com/pcshrosbree/spruit/issues/28)

## Context

*C* is the checkpoint's event. *A file that cannot be read* is one in the archive tier or a damaged one, as in decision 0076. The *old list* is the complete list after which the reader asked the hub, or, if it asked nothing, the one with which it went on without such a file. A file that appears while the answer is on its way is not in the old list.

A Capture file can appear late, with a name that sorts before one that is in the old list. Then the reader comes to a file of the old list again, behind the late one. Decision 0076 says in point 3 that the hub's answer settles the old list, and in point 7 that a file that cannot be read ends the read once C has been found. Both can apply at once.

*Settled* means: the reader needs the file neither to find where the read begins nor to give events, and does not ask for it for that. After an error, the search for a number at which a new read can start ([decision 0070](0070-a-file-that-cannot-be-read-ends-the-read.md), point 9) still looks at settled files.

## Decision

1. **If the hub has confirmed C, the files of the old list stay settled for the whole read,** as the old list had them. That holds also if a late file brings C and sorts before one of them. The hub named C as its newest event after the list was complete, so no file of that list holds an event after C. A file that has another version in a later list counts as a new file.
2. **If a read of files only has gone on with a gap item instead, the files that it has gone past are settled only for a time:** until C has been found, or the read has given its first event. This is the case when the program has chosen to go past such files, and the hub has not confirmed C. Nothing has shown then what the files hold, and the gap item covers the events only up to the next one that the read gives. Until then, the reader does not look at these files again, also if one can be read again. So the read can miss events in a file that somebody has brought back in time, also the event *at* which it was to begin. The gap item covers them. After that, one that lies further on is needed like any other file, and ends the read if it cannot be read.
3. **A start at the newest event that begins with a gap item leaves out a late file whose name sorts before the last file that could not be read at the start,** by a format of names that sorts in the order of the windows. The end of the files is taken to be in that last file, and the program asked for what comes after it. The reader warns, as it does for every late file that it leaves out ([decision 0070](0070-a-file-that-cannot-be-read-ends-the-read.md), point 12). Empty files behind the last file that could not be read do not count.
4. **The three groups of faults in decision 0076, point 9, hold for every resume,** also if no file is in the archive tier or damaged. As there, only files that can hold C count. A file that was listed, and is gone when the reader asks for it, belongs here. Point 10 there is about one that is not in the list.
5. **A sequence number before C that does not rise is a fault of the second group.** So a file that has changed or gone gives the error first, if it can hold C: a new read lists the files again and may get further.

## Consequences

- **Points 1 and 3 let a read go on** where one reading of the old words ended it. Points 4 and 5 change only which error a read ends with.
- **Point 1 rests on what decision 0076, point 3, rests on:** an answer that is up to date, and one unbroken history of the partition. The answer holds for one read. A new read from the same checkpoint starts afresh, and can end at a file that was settled for the one before.
- **Point 3 can leave out an event that the program would have wanted.** If the file that could not be read held nothing, a late file from before it can hold an event newer than any that was there at the start. The gap item at the start covers it, and the reader warns.
- **The specification changes:** ITEM-18, ITEM-19 and ITEM-22. The shared cases have one list of files each, so they cannot show points 1 to 3 yet. Two cases show points 4 and 5.

**Not settled here:** three questions about a read that also uses the hub, while it has not given its first event. In each, the rules allow two answers. They are marked as open in ITEM-19, and [#40](https://github.com/pcshrosbree/spruit/issues/40) is to settle them with the other rules for the live reader:

- *The hub has confirmed C, and then the link breaks or stalls.* Neither source holds C, and either there is no later event, or the earliest one has the number c + 1. The rule for a lost place gives a gap item. By the hub's answer, and by the next number, none is due so far. If the earliest later event has a greater number, the break has to be reported in any case, whichever source brings the event. An earlier gap item with no *next found* covers it, and then there is no second one.
- *The reader is live and has to look in both sources again. Neither holds C, and both hold the same earliest event after it.* The rule for a live reader stays live. The one for a resume goes by which source the program reads first.
- *The read has gone past files with a gap item, and then the link stalls.* The search in the files can ask for them again and end the read, or leave them settled, as point 2 does for a read of files only.

## Alternatives considered

- **For point 1: end with the file's error.** That is the plainer rule: once C is found, every file counts. But the program would stop for a file that is known to hold nothing for it.
- **For point 2: let the files stay settled here too.** The read would then go past a file behind events that it has already given. Decision 0070 leaves open whether that should ever be possible.
- **For point 3: read the late file.** The read could then give events from before the end of the files, although the program asked for new ones only. The file that cannot be read would come right behind them, and end the read.
- **For point 3: take the last file of the old list as the boundary, whatever it holds.** An empty file at the end would then keep out more late files than needed.
