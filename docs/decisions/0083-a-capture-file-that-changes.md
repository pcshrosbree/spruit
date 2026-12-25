# 0083. A Capture file in storage that changes while it is read, or after that

> *Somebody can replace, delete or archive a Capture file while a read is in the middle of it. The reader then uses what has arrived up to the first missing byte, and ends with the error only when it needs that byte. If the last file that gave events is listed again in another version, the reader does not read it again, and warns.*

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Adds to:** [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (points 1 and 12) and [0079](0079-which-files-stay-settled-at-a-restart.md) (points 1 to 3)
- **Issue:** [#28](https://github.com/pcshrosbree/spruit/issues/28)

## Context

**We have not seen Capture do it.** In [one run](../../spikes/results/capture-files-run.md#files-that-come-late), no file had another length or another ETag, the mark that storage gives each version, in any of 4,137 listings, and 999 files had the same content when they were downloaded a second time. But a person, a script or a rule in storage can replace, delete or archive a file.

**Storage shows it.** By [decision 0072](0072-the-storage-library.md), point 7, the reader asks for every part of a file in the version that was listed. In [the same run](../../spikes/results/capture-files-run.md#storages-answers), with copies of files in an ordinary Blob Storage account, storage then refused the second part of a file that had been replaced after the first. It has other answers for a file that is gone and for one in the archive tier.

**Decision 0070 leaves two points.** By its point 1, the events before the fault come first. But a file that changes has no fault at a fixed place: how far the reader has got depends on the size of its parts, on reading ahead and on timing. And its point 12 is about a new file that belongs before one that has given events. It does not say what holds if that one itself comes back in another version.

## Decision

### A file that changes in the middle of a read

1. **What has arrived up to the first missing byte counts, and nothing behind it.** These are the bytes of the listed version, without a hole, from the place where the reader began in the file. The decoder goes through them as always. Events that are due come out, and if it meets a fault, that fault decides, by the ordinary rules ([CAP-3](../../spec/capture-file.md#reading)). Only when it needs a byte that is missing does the read end with the error of decision 0070. A block that has arrived behind a hole gives nothing. It is the same if the file is gone, or in the archive tier by then.
2. **A failure in reading ahead waits.** It does not overtake an earlier part that is still on its way or is tried again. [Decision 0080](0080-a-capture-file-is-read-from-a-local-disk.md), point 7, has the same for a disk.
3. **While the reader looks for a start,** [ITEM-19](../../spec/stream-items.md#starts-and-resumes) says which faults count, and when a read can do without the file.
4. **How far the reader has got is not fixed.** Two reads can give a different number of events before that error, and so can .NET and Rust. That breaks no promise: the two readers give the same stream for the same inputs, and a file that is replaced at some moment of a read is not the same input twice. If the same bytes have arrived and the same failure follows, the two readers give the same result, except where the specification expressly allows a difference.

### A file that is listed again in another version

5. **It counts as a new file,** at the same place in the order, in every read that lists again. Decision 0079, point 1, says so for one case. A read with an end lists once ([decision 0064](0064-a-read-can-end-when-it-has-caught-up.md)), so it never sees one.
6. **If it is the last file from which this read has given an event, the reader does not read it again, and warns.** That is what decision 0070, point 12, says of a file that belongs before that one. A file that has given no event sets no such boundary. As long as the read has given none at all, the rules for its start hold for the new version, as for any new file.
7. **Files that a start has gone past with a gap item** stay out for the same time as before, in every version:
   - *On a resume in a read of files only,* until the checkpoint's event has been found or the read has given its first event (decision 0079, point 2). After that, one that lies further on is needed like any other.
   - *At a start at the newest event,* the last file that could not be read stays out for the whole read, and the reader warns. The end of the files is taken to be in it, and nothing shows which events of a new version came after the start. Decision 0079, point 3, says it of the files before that one.
8. **The reader warns once for the file of point 6, and once for that of the start at the newest event,** in however many listings and versions it comes back. It has to remember the first as long as that file is the last one that gave an event, and the second for the whole read.

## Consequences

- **Events that only the new version has do not come out as long as it stays out.** The warning goes to the log. The stream has no item for the change itself. The ordinary checks from one file to the next still hold, and can give a gap item ([decision 0071](0071-a-step-between-two-files-is-a-possible-gap.md)).
- **A new read from a checkpoint after the last event can bring the rest,** if the new version can be read and still holds that event. It brings only what comes after it.
- **A file that the reader has finished with can go.** That gives no error and no warning of its own.
- **The specification changes:** ITEM-19 and ITEM-22. The shared cases stay as they are: a file in them changes before the reader's first request, and each case has one list of files. Points 1 to 4 are for each language's own tests, with a storage server that changes a file between two parts.

**Not settled here:** what this means for a read that comes back from the hub to the files ([#40](https://github.com/pcshrosbree/spruit/issues/40)).

## Alternatives considered

- **For point 1: give nothing of a file whose download fails.** A fault that is found later, as the file is decoded, would still let earlier events through. And the reader would have to keep each whole file in memory or on a disk before its first event, also when nothing goes wrong. Capture can be set to close files at up to 500 MB, and that is no bound on their size.
- **For point 6: end the read with an error.** Nobody could overlook it. But a file that somebody only writes again, with the same events, would stop a read that had finished with it.
- **For point 6: look for the last event in the new version, and go on behind it.** What was added at the end would come out by itself. But each new version needs another search, which holds up later files, and rules for the case that the event is not there, or is another one. What was changed before that event would stay unseen. This way of going on can be added later.
- **For point 6: tell the program in the stream too.** It would be a new kind of item, with rules for its place. It can be added later.
- **For point 7: read the new version at a start at the newest event.** It could bring events from before the start, although the program asked for new ones only. Leaving it out can lose new ones that were added to it.
