# 0070. A file that cannot be read ends the read

> *If the reader needs a Capture file and cannot read it, the read ends with an error. The error says whether another try can help, whether somebody has to act, or whether the file itself is bad. It names the last event that was delivered and, where the reader can find it, a number at which a new read can start behind the file. A read that goes past a bad file by itself can come later, as an option.*

- **Status:** Superseded in part by [0075](0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), [0081](0081-several-capture-files-of-one-second.md), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md), [0097](0097-capture-files-can-hold-two-histories.md), [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md), [0130](0130-more-exact-rules-for-reading-files-from-storage.md), [0131](0131-a-start-at-an-offset-where-the-number-does-not-rise.md), [0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md), [0151](0151-only-a-files-first-event-rules-out-earlier-files.md), [0177](0177-a-resume-in-the-files-and-the-hub.md), [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md), [0186](0186-the-look-into-the-files-at-a-lost-place.md) and [0201](0201-when-a-file-does-not-answer-at-a-start-at-a-number.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#27](https://github.com/pcshrosbree/spruit/issues/27), its questions on errors in a file

## Context

Some failures were settled one by one: an unexpected schema ([0035](0035-an-unexpected-capture-schema-stops-the-read.md), [0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)), a faulty block ([0041](0041-nothing-of-a-faulty-block-is-delivered.md)), and an event that cannot be used ([0069](0069-the-good-events-before-a-bad-one-are-delivered.md)). Each ends the read with an error. Still open were:

- a file with a damaged header, one that was cut short, one that has gone or changed, and one in storage's archive tier;
- whether a gap item comes before the error;
- how a program gets on after such an error.

The first reader of a partition's files cannot be built without these answers.

## Decision

### What ends a read

1. **If the reader needs a file and cannot read it, the read ends with an error.** The events before the fault that are due in this read come first. Of a block that cannot be decoded there are none (decision 0041). Of a block with an event that cannot be used, it is the good ones before that event (decision 0069). That holds for every read of files, that of one file in memory included. For now there is no option to go on behind the file.
2. **The error is of one of three kinds,** because a program does something different for each. What [decision 0043](0043-the-public-error-for-a-refused-capture-file.md) says of the public error for a refused Capture file stays.

   | Kind | Examples | What helps |
   | --- | --- | --- |
   | A request failed | The network, throttling, storage that does not answer, a part of a file that arrives shorter than asked for | Another try. The reader makes some itself before it gives up ([#106](https://github.com/pcshrosbree/spruit/issues/106)) |
   | Somebody has to act | Storage refuses the right, the container does not exist, the file goes over a limit that the program set, the file is in the archive tier | Another try helps only after that |
   | The file cannot be used | It is damaged, the reader refuses its codec or its schema, an event in it cannot be used, it changed after it was listed, or it has gone since | If it changed or has gone, a new read, which lists the files again. Otherwise the file has to be mended or replaced |

3. **A file that ends too early is told from a request that failed by its length.** Storage says how long the file is. If fewer bytes arrive than the reader asked for within that length, the request failed. If the file itself ends inside its header or a block, it is damaged. One that was cut off exactly between two blocks looks whole, and nobody can tell.
4. **Every part of a file has to be of the version that was listed.** Storage gives each version a mark (its ETag). If a part has another one, the first part included, the file has changed, whatever the length of that part.

### No gap item for the failure

5. **The failure itself gives no gap item.** After an error the stream does not go on, and the error says where it stopped.
6. **A gap that a check has found still comes first.** A check has found one as soon as the fields that can be used show it, in whatever order the reader looks at them. The upper side is given if the number and the time of the event there can be used. Otherwise it is empty (`null`, as [ITEM-16](../../spec/stream-items.md#gap-items) has it). A check that the failure leaves undecided gives no gap item. A mismatch, as in [decision 0062](0062-another-event-under-the-same-number.md), is only found if both events have a number, an offset and a time that can be used.
7. **The reason `archive-unreadable` is kept for a read that goes past a file.** As long as there is no such option, no stream has it. Until now, a file in the archive tier was to give this gap item before the error too.

### How a program gets on

8. **The error names the last event that this read delivered,** if there is one, by its sequence number. In a group that is the partition's own read, and the merged stream may have given that event up.
9. **If the file cannot be used, the error also gives a sequence number at which a new read can start behind the file,** where the reader can find one. It is the number of the first event in the next file that holds events, by the list that this read has. The reader looks for it after the failure, and gives up at the first thing that goes wrong. If this read has delivered an event, the number has to be greater than that event's, or the error gives none.
   **A new read that starts there gives up everything before that number that the program has not had.** That is the rest of the bad file, and also a file that has appeared in between since. The new read does not report it.
10. **While the reader looks for a start in the files, only some faults count:**
    - *For a start at a sequence number,* an event in a later file with the wanted number or a lower one rules out every earlier file. A failure in a file that is ruled out does not end the read. If the reader cannot rule out a file that it cannot read, the read ends with the error. If there are several such files, the first in the order of the files gives it, whatever the order of the search. Such an event also shows that the start is not before everything that is held, so the reader need not find the earliest event for that.
    - *Of the events before a start at a sequence number or a time,* and of those before a checkpoint's event, the reader judges the numbers, and for a time the enqueued times too. If one of these cannot be used, or a number does not rise, the read ends, since nobody can say then where the start is. Any other fault in such an event does no harm.
    - *For an offset,* only the offsets count, and decision [0055](0055-where-a-read-can-start.md), point 10, stays: the search goes on in the next file after one that cannot be read.
    - *The event of a checkpoint, and the one that has the offset,* need a number, an offset and a time that can be used, also if the read starts after them.
    - *From the first event that is due,* the ordinary rules hold.
    - *Before a block has been decoded whole,* what the reader learns from its first bytes only guides the search. It gives no gap item, and no number for an error.

    This rests on the assumption that the [reader page](../design/reader.md#seeking) names: the numbers of one file end before those of the next begin.

### Two things that are no failure

11. **A listing succeeds, and no name in it matches the format.** A wrong format looks like an archive to which nothing has been written yet. The reader warns once, and names the container and the place where it looked. Everything else is as for an empty archive.
12. **A new file belongs before one from which this read has already delivered an event,** by a format of names that sorts in the order of the windows. The reader does not read it, since its events could come out of order. It warns. A file without events, or one that the reader only looked at in a search, does not count here.

## Consequences

- **A job that is started again stops at the same place,** if it reads the same bad file again. Somebody has to act before it goes on. Each partition stops for itself. In a group, the merged stream ends ([decision 0032](0032-how-a-merged-stream-ends.md)), and so does a run with all its assignments ([decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md)).
- **An ordinary read of one partition can get past a bad file:** it starts at the number in the error, with `AtSequenceNumber`. After an event without a usable time or offset, a program can also try the number after that event's, in the same block. The error does not propose that, since the number may be wrong as well.
- **For a group, and for a run that keeps its progress, it is awkward.** A group cannot start at a sequence number (decision 0055, point 12). A run goes on from its checkpoint, and as the [API page](../design/api.md#say-where-to-start) has it, its plan takes no start at a sequence number. Until there is an option to go on, a job that is to get the rest of its events needs the file mended, or a sound copy in its place.
- **Moving a bad file away can lose more than the rest of it.** Every event in it that the program has not had is left out, in a group also some from before the fault. The ordinary rules decide whether a gap item reports that. If the checkpoint's event was not in the file, nothing may report it yet ([#21](https://github.com/pcshrosbree/spruit/issues/21)).
- **Sound events behind the fault wait too,** in the same file and in later ones.
- **It settles for most starts what decision 0069 left open:** which events the reader has to check when it looks for one.
- **The specification changes:** ITEM-22 is new, and ITEM-16 to ITEM-19, ITEM-21, CAP-3, CAP-33, CAP-34, EVENT-4, EVENT-5 and MERGE-17 are brought up to date. The names of the three errors for an event that cannot be used are no longer provisional in the shared test cases.

**Not settled here:**

- **An option to go past a bad file, with a gap item.** It would change decisions 0037, 0041 and 0069 for such a read, and lose sound events behind the fault. It can be added later without breaking a program.
- **Whether a read that may go live takes the remaining events from the hub** ([#114](https://github.com/pcshrosbree/spruit/issues/114)), as does what the reader does with an unexpected schema in a file without events.
- **What a file's failure means in a check that the reader makes by choice,** while it reads well in the hub.
- **Files whose numbers overlap,** and a file that begins with a number no greater than the last one before it ([#21](https://github.com/pcshrosbree/spruit/issues/21), #27).
- **How often a failed request is tried again, and for how long** (#106).
- **The types of the errors in each language,** and all names in them.

## Alternatives considered

- **Go past every bad file, with a gap item, as the default.** A job would never stop. But a program that does not look at gap items would lose events and not notice.
- **Offer the option now.** Then a group could get past a bad file at once. But the first reader would need the rules for what is skipped, and what a checkpoint may say behind such a gap. They can follow when the simple form works.
- **A gap item before every such error.** A program that only looks at gap items would see the failure there. But each new try would give the same gap item again, and after the file has been mended, nothing was missing at all.
- **One kind of error for everything.** A program could not tell a passing fault from a file that will never be readable, and would either try for ever or give up too early.

## References

- [The public error for a refused Capture file](0043-the-public-error-for-a-refused-capture-file.md): what an error may say of a file.
- [How the reader finds a starting place](../design/decoder-boundary.md#finding-a-starting-place).
