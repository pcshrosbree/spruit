# 0201. When a file does not answer at a start at a number

> *A read of Capture's files and the hub is to start at a sequence number, and a request for one of the files fails. Spruit asks for that file once more before it asks the hub. If it fails again, and no other file settles the matter, the read ends with that error. So neither a gap item nor the first event rests on a file that nobody has read.*

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** Peter Shrosbree, by delegation
- **Adds to:** [0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md), whose points 1 to 5 are for a read of files only
- **Supersedes in part,** each only at a start at a sequence number in a read of files and hub that looks in the files first:
  - [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (points 6 and 10), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (point 9, its last sentence) and [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (point 8), as 0134 does for a read of files only;
  - [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md) (point 2), that the reader asks the hub if the files don't hold the event with the number. It first asks again for files that haven't answered, and may end there;
  - [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md) (point 1), that the read ends at once if the files' first event is damaged. It first asks again in the same way
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

No program can read a partition from storage or from a hub with Spruit yet.

## Context

**A start at the number N looks in the files first.** If they hold N, the read begins there. Otherwise the reader asks the hub, and the two together say with which event the read begins, and whether something is missing in front of it (0164).

**A request for a file can fail on the way.** If another try could have helped, the search goes on without that file (0130, point 8). For a read of files only, 0134 says when Spruit asks for it again, and that no gap item comes as long as it hasn't answered. For a read of files and hub, that was open.

*For example,* a read starts at 5. The first file holds 3, the second one begins with 7, and the request for the third one fails. The third one begins with 5, as can happen if the files hold two histories of the partition ([0097](0097-capture-files-can-hold-two-histories.md)). It would have answered a moment later. Without it, 5 looks like a hole in the numbers, and the read would begin with a later event.

**The hub can't make up for the file.** If it doesn't give N, N can be a hole, or the hub can have removed it. Its oldest number is there to tell the two apart, but it can lag behind (0164, under Consequences). *For example,* the hub has just removed 5, gives 6 as its first event, and still names 3 as its oldest. Then nobody would hear of 5, although the file that hasn't answered may hold it.

## Decision

This is for a read that uses the files and the hub and looks in the files first, at a start at the number N, or after N − 1. *A failed request* is one of those in 0130, point 8. *F* is the files' first event from N on, as in 0164.

1. **The points 1 to 5 of 0134 hold for this read too,** as far as they are about a start at a sequence number. Point 2 below says what is different.
2. **If the search doesn't find N itself, it doesn't end with the start,** also if the files hold events below and above N. The start isn't settled then, since the hub has a say in it. So step 4 of 0134 holds here as well: before it asks the hub, the reader asks once more for each later file that hasn't answered. Then the search ends like this:

   | The search in the files ends with | What comes |
   | --- | --- |
   | N itself, and it can be used | The read begins with N. Spruit asks for a file behind it when the read gets there |
   | A fault, such as an F that can't be used | The error that 0134, point 4, chooses: of the faults that count, the first one in the order of the files. No gap item comes, since the hub hasn't been asked (0182, point 1) |
   | Neither, and a request that counts has failed again | The error of its request, without an event and without a gap item. The reader doesn't ask the hub. If there are several such files, the first one in their order gives the error |
   | Neither, and every file that counts has answered | Everything goes on as without a failure, by 0164 and the records beside it |

   *A failed request doesn't count* if all bytes that the search needs of its file have come (0134, point 4). A fault in those bytes still counts. And nothing counts of a file in front of one that has answered and begins with N or a lower number (0070, point 10, as [0151](0151-only-a-files-first-event-rules-out-earlier-files.md) has it).
3. **The limit that the requests of the search share ends with the search in the files,** before the first question to the hub. If it is over sooner, the program gets the error of the request that started it (0130, point 10).
4. **A file that can't be read for another reason** counts as one that has answered, as in 0134, point 4. It is damaged, for example, or has gone, or storage refuses it. Such a file behind the place where the search ends doesn't keep `start-unavailable` back, and its error ends the read only if the read gets there.
   - *If the read goes to the hub first, it may never get there. So Spruit warns once for that start,* as soon as the read is in the hub: because it begins there, or because it switches to it before it has come to such a file. It doesn't warn of a file that a later one rules out, nor if the files hold N. That holds for every kind of fault, a refused right included. The warning gives the number of such files, the name of the first one in the order of the files, as the text of an error shows it, so at most 1,024 bytes ([0112](0112-how-much-of-a-files-name-an-error-keeps.md), point 3), its kind of fault, and that the read went on in the hub. It has no address, no token and no text of storage's answer.
   - *In front of F, or if the files hold no event from N on, the search needs the file,* since it can hold N also in a single history. Then it is a fault of the table's second row, and the read ends with its error.
   - *No library has a way for warnings yet.* This one has to work before the first release that can read from storage and from a hub.
5. **A failure of the program's own retry strategy, a lack of memory and a mistake of Spruit's own** end the read as before, in the order of [0200](0200-which-error-ends-a-read-when-several-wait.md).

*Examples,* with N = 5. X is a file whose requests fail each time. The others answer, and the numbers are those of their events:

| The files, in order | What comes | In a read of files only |
| --- | --- | --- |
| `3 5`, X | 5 | 5 |
| `7`, X | The error of X | The same |
| `3`, X, `7` | The error of X | The same |
| `3`, X | The error of X | The same |
| `3 7`, X | The error of X | 7 |
| X, `4 7` | By 0164, as if X weren't there | 7 |

The same with D, a file that is damaged before its first event:

| The files, in order | What comes | In a read of files only |
| --- | --- | --- |
| D, `7` | The error of D | The same |
| `3`, D | The error of D | The same |
| `3 7`, D | By 0164. If the read goes to the hub before D, the warning | 7, then the error of D |

## Consequences

- **No such read begins behind N, or calls N missing, while a file that the search still needs hasn't answered.**
- **A read can end with an error although the hub could have given N.** A new start helps once the file answers. In an outage, a program that only needs new events can start at the newest one, for which the reader needs no file.
- **If N is a hole, this read can end where one of files only begins,** although nothing is missing: the fifth example. That takes a file behind the next event that fails twice. The program then hears earlier of a file that the read would have needed soon, unless it had gone on in the hub. But whether the files hold two histories can't be told at that moment.
- **In an outage, the error comes later,** by one more request for each such file. All of them share one time limit.
- **An earlier history can still be passed over,** as before. If a file of a later one begins with N or a lower number, nobody hears that the earlier one may hold N as well (0097, point 6).
- **A damaged file behind F can hide N if the files hold two histories.** Mostly, something else speaks up: the two histories don't fit together (0162), or the read begins in the files and ends with that file's error when it gets there. What is left is a read that begins behind N and goes to the hub before it comes to that file, although the files and the hub show no other history. There, the warning of point 4 is the only sign, and until a library has it, there is none.
- **The specification changes with this record,** in ITEM-19. Four shared cases come with the code: a later file with N that answers the second time; a file that never answers; the same where the other files make N look like a hole; and the same behind an event without a time that can be used.

**Not settled here:** the same for a checkpoint and for a live read that has lost its place; 0134, point 6, which neither library has yet; and a read that looks in the hub first.

## Alternatives considered

- **Ask the hub before the read ends,** and begin there if its first event is N. Nothing would be missing in the hub's own history, and the program would get on in an outage. But with two histories, the hub's N can be another event than the file's. Which of the two comes would depend on a failed request, and nobody would hear of it.
- **Keep the error, ask the hub, and give the error only in place of a gap item.** More reads would begin. But if the hub's oldest number lags, N could be passed over without a word.
- **End the read at the first failure.** It is simpler. But the next request mostly works, and a read of files only asks again too.
