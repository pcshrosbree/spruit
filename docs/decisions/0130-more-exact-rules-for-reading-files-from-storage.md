# 0130. More exact rules for reading a partition's files from storage

> *To read a partition, Spruit lists its Capture files, looks for the start, and then reads one file after the other. This record says what holds if the list leaves something out or is very long, if storage fails while Spruit looks for the start, and if the program's memory runs out.*

- **Status:** Superseded in part by [0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md), [0137](0137-when-memory-runs-out-or-spruit-makes-a-mistake.md), [0148](0148-when-memory-runs-out-while-a-hubs-token-is-fetched.md), [0181](0181-no-question-about-a-name-whose-last-entry-is-a-file.md), [0186](0186-the-look-into-the-files-at-a-lost-place.md), [0200](0200-which-error-ends-a-read-when-several-wait.md) and [0201](0201-when-a-file-does-not-answer-at-a-start-at-a-number.md)
- **Date:** 2026-12-28
- **Deciders:** Peter Shrosbree
- **Adds to:** [0074](0074-the-plain-read-of-a-file-in-memory.md) (point 4), [0085](0085-how-long-spruit-waits-for-storage.md) (points 4 and 5), [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (point 8), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (points 21 and 22), [0104](0104-rare-moments-of-a-storage-request.md) (points 1 and 3), [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (point 8), [0111](0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md) (point 5), [0122](0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md) (points 2 and 5) and [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md) (point 1, on what the program gets when a lack of memory in a shared fetch ends the search for a new start: point 12)
- **Supersedes in part:**
  - if a lack of memory ends the search for a new start (point 12): 0107 (point 8) and [0126](0126-rare-moments-of-a-token-for-storage.md) (point 9), that the program gets a lack of memory;
  - if a request ends for lack of memory: 0090 (point 7) and 0126 (point 7), on what the strategy hears for a try whose outcome is known but whose wait has had no `Ended` yet (points 13 and 14), and [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md) (point 7) and 0104 (points 4 to 7), on what counts first: a cancellation, or what else had ended the request before `Ended` (point 15);
  - if a request fails while Spruit looks for the start: [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 10), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (point 9) and [0079](0079-which-files-stay-settled-at-a-restart.md) (point 4), on which file gives the error;
  - for a page of the list with an invalid `Content-Length`: 0104 (point 8), [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (points 1 and 5) and 0126 (point 5);
  - if the list has a name more than once: 0122 (its consequences), "one request for each such entry";
  - 0111 (its consequences): "about 400 MB" and "about 40 bytes" for each file
- **Issue:** none

## Context

**To read a partition from storage,** Spruit lists its Capture files, looks for the place where the read starts, and then reads one file after the other, in parts.

**The older records settle the ordinary way.** In these cases, they leave something open, or say something that this record changes:

- the list is very long, names a file twice, or leaves out the length of a file;
- storage fails while Spruit looks for the start;
- a request for a part fails, and the program needs the bytes only later;
- memory runs out, or the program's retry strategy fails, in the middle of all this.

They came up while both libraries were built and run on the same test cases.

*For example,* a partition has a hundred files, and storage goes down while Spruit looks for the start. Spruit asks for one file after the other. If each of these hundred requests takes its full five minutes, the program waits more than eight hours for an error.

**For a program, three things depend on the answers:** whether a read goes on that can still work, how soon an error comes, and how much memory the list takes.

No program can read files from storage with Spruit yet.

## Decision

### The list of files

1. **Spruit keeps the ETag of each listed file as text.** All ETags of a list together may have 400 million characters. With more, the read ends with the error that the list is too long, as with the bounds of 0111, point 5. An ETag counts each time that its file is listed.
2. **A page of the list with an invalid `Content-Length` counts as an answer that broke off before its first byte,** whatever its status is, and Spruit may try again. What *invalid* means is in [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md), point 4. So a whole page can be thrown away, and a refusal with such a length doesn't say what was refused.

### An entry without a length, or with the length 0

Spruit asks storage whether such an entry is a folder (0122, point 2). It looks at the status first, as point 3 below says. If the entry is a file, Spruit uses the same answer as points 5 to 7 say. Where "somebody has to act", the error names no number at which a new read can start.

3. **If storage reports success with another status than 200,** somebody has to act.
4. **If the list has a name more than once, Spruit asks once.** The answer holds for each of these entries that has no length above 0.
5. **If the list gives no length, Spruit takes it from this answer.** From then on it counts as if the list had given it. The length counts only if it has 1 to 19 digits and nothing else, and is not above 9,223,372,036,854,775,807. If there is none that counts, somebody has to act.
6. **If the length is 0, Spruit compares the ETag of the answer with the listed one.** Another one means that the file has changed. If the answer has none that counts, somebody has to act. If it is the same, the file is damaged, except in the case of point 7: no whole Capture file is empty.
7. **If the list says 0, and the answer has the listed ETag and a length above 0,** one of the two is wrong. Somebody has to act.

*How we read 0122 for warnings:* Spruit asks before it would warn about such an entry. It doesn't ask about a name that only almost fits, so a folder with such a name gets the ordinary warning.

### Storage fails while Spruit looks for the start

A read from a checkpoint that names an event, at a sequence number, or at the newest event of the files looks through the files from the last one back. A checkpoint from before the first event can also name a start to make again. Then the rule for that start holds.

8. **If a request fails there, and another try could have helped, the search goes on.** But the first such failure starts one more limit, which all further requests of the search share. It is as long as that of one request, and a later failure doesn't start it anew.
   - *Such a failure is:* the limit is over, a wait doesn't fit, the strategy refuses or gives up, or no token comes. A failed request for a part that was fetched ahead is none, unless the search needed the part before the request failed.
   - *The search ends* when Spruit knows with which event the read begins, or that the files don't hold one yet, or that the read ends with an error. At a checkpoint, it ends at the checkpoint's event.
   - *If it comes to the same file again,* Spruit asks for it anew, within the time that is left. What it learns then counts, also for whether the start is before the earliest event.
   - *If the file rules out earlier ones then,* nothing that the search has met in those counts any more. That holds for a checkpoint and for a number. So on the way forward, a fault ends the search only when no later file can still rule out the file with the fault.
9. **If the search ends in time, the result is the same as without this limit.** If it ends with an error, the older records say which file gives it. If it finds the start, each later request has a limit of its own again. If the read then comes to the file whose request had failed, Spruit asks for it anew.
10. **If the shared time ends first, the program gets the error of the request that started it,** and no events. That is so also if Spruit has met a file since then that has changed or gone.

*For example,* a read starts at number 10. The first file holds 10 and 11, and the request for the second one fails. The search goes on to the first file. If that answers in time, the program gets 10 and 11, and then Spruit asks for the second file again.

A search for an offset stays as it is: the first such failure ends the read (0093, point 14).

### A part of a file that has failed

11. **Once the start is found: if a request for a part has failed for good, the read ends with that failure as soon as it needs a missing byte.** The events that are due from the bytes that came still come out first. Spruit makes no new request for the rest, however long the program has taken over these events. A part of which the read had needed no byte yet is asked for afresh, as before (0085, point 5).

### If something fails in the search for a new start

12. **After a file that can't be used, Spruit looks for a number at which a new read can start.** If an exception or a panic of the retry strategy, or a lack of memory, ends that search, the program gets the file's error, without such a number. The other failure shows in Spruit's telemetry, in the way and by the time that 0132, point 9, names. In Rust, this holds only where the panic or the lack of memory doesn't end the process.

### If memory runs out

13. **If a request to storage ends for lack of memory, and a wait that the retry strategy granted has had no `Ended` yet, the strategy hears `Abandoned`,** also if storage had already answered. If `Ended` throws or panics then, the lack of memory still counts, and the strategy's failure shows in Spruit's telemetry, as 0132, point 9, says. The program gets the lack of memory if it ends the read, except in the search of point 12. In .NET, an exception of the strategy that holds a lack of memory inside it counts as a lack of memory. In Rust, this point holds where Spruit itself asks for the memory. Elsewhere, an allocation that fails ends the process.
14. **In .NET, the same holds for the fetch of a token for storage.** In Rust, an error of the program's credential counts as a failed attempt, also if it reports a lack of memory.
15. **In .NET, a lack of memory goes before the program's cancellation,** if both have happened before the program hears of either. It also goes first if `Ended` runs out of memory and something other than the strategy had already ended the request: a cancellation, the limit, a token that didn't come, or a failed try after which Spruit cannot try again, such as when the name of the storage account has never been found. If another call of the strategy had already thrown, 0093, point 21, still holds. But a request that a cancellation or its limit has already taken out of the wait for a shared token no longer hears how that fetch ends (0126, point 7, and 0132). In the search of point 12, the program gets the file's error in that case too (0104, point 7). In Rust, nothing comes out once the read has been dropped.
16. **If a gap item between two files is due, and memory runs out when Spruit makes the events behind it, the gap item still comes out.** Then the read ends with the lack of memory. No event of that block comes out, as 0074, point 4, says for one file.

## Consequences

- **In an outage, the search for the start ends after two limits at most,** by default ten minutes, from the moment when it needed the first request that failed. A strategy that doesn't return can hold it up longer (0126, point 10). If the program has switched the limit off, the shared one is off too, and an outage can hold up the search for ever.
- **If that search ends with the error of a file that can't be used, the error can come later still.** Spruit first looks for a number at which a new read can start (0070, point 9). Each request has a limit of its own. The first failed request that the search needs ends it. A failure in fetching ahead does not count. So an outage adds at most one more limit. Requests that are slow but succeed can add more. A cancellation ends this search too. As in the first search, a strategy that doesn't return can hold it up longer, in .NET even after a cancellation.
- **Which error comes can depend on timing, and a slow file can cost events that are there** (point 10). A new read searches again.
- **The list of files takes memory and time.** Measured in .NET, on one computer, with 10 million files of a usual kind: 500 MB, about 755 MB at its highest moment, and a second to put it in order. The largest list that we know of within the bounds: 1,092 MB, about 1,550 MB at its highest moment, and most of a minute. A program can cancel meanwhile. All this is for one partition: a program that reads several has a list for each. Rust isn't measured.
- **The specification follows** in ITEM-19, ITEM-22 and ITEM-24. Points 2 to 7 and 11 are there already, in ITEM-23 and ITEM-24.

## Alternatives considered

- **For point 1, keep usual ETags as numbers.** For the usual list, it takes about a third less memory once the list is in order, and a fifth less at its highest moment. But with a mistake in the way back to the text, a sound file looks changed.
- **For point 2, let .NET take a whole page with such a length.** But the same answers would give a list in one language and an error in the other.
- **For point 5, end the read.** That refuses a sound file.
- **For point 8, end the read at the first failure.** But if one file keeps failing, no read gives the events before it.
- **For point 8, let what the search has learnt so far decide which files count, and ask for none again.** It is less code. But a short fault of storage can then end a read that doesn't need that file.
- **For point 8, leave each request its full limit.** But with a hundred files, an outage could show only after eight hours.
- **For point 11, make a new request with a full limit.** But one part could then get several limits.
- **For point 12, give the program the exception.** But it wouldn't hear then which file is bad.
- **For point 12, give the program the lack of memory.** But it wouldn't hear then which file is bad, and with the same files that can come again at every read.
- **For point 13, tell the strategy `Answered`.** It could then take storage for alive although nobody had answered.
- **For point 15, let the cancellation go first.** But the program would never hear then that memory was lacking.
- **For point 15, let what had ended the request count if `Ended` then runs out of memory.** But the program wouldn't hear that memory was lacking, and for a shared token it does.
- **For point 16, end the read without the gap item.** A program that reads again from its last event then doesn't hear of the same break twice. But one that stops at the error never hears of a break that Spruit has found.
