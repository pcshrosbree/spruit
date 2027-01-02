# Partition cases

> *The Capture files of one partition, each case with the stream that a reader has to give for them, shared by the .NET and Rust implementations. The events are invented and the expected streams are written by hand from the specification. The tests of both libraries read every case.*

The cases in [`testdata/stream/`](../stream/README.md) read one file. These begin where one file ends: what a reader does as it goes from one file to the next, and what comes out if a file between them is empty or damaged. They also show where a read begins, for each kind of start and for a resume from a checkpoint.
In some cases a file changes or goes away after it was listed, or is in the archive tier.

## A case

A case has the form of [a stream case](../stream/README.md#a-case), and the same script makes its Capture files, if it has any. What differs:

| Key in `case.json` | Meaning here |
| --- | --- |
| `read` | `files-only`: a read of the partition that uses its Capture files alone ([decision 0053](../../docs/decisions/0053-which-source-a-read-uses.md)) |
| `start` | Where the read starts ([Starts](#starts)) |
| `first_checkpoint` | The checkpoint that stands right before the first event of the stream, or at its end if no event comes out ([Checkpoints](#checkpoints)). `null` if there is none |
| `until` | `caught-up`: the read ends when it has given what the files hold ([decision 0064](../../docs/decisions/0064-a-read-can-end-when-it-has-caught-up.md)) |
| `asks_hub` | `false`: the program forbids the question to the hub, so the reader knows of no event but those in the files |
| `files` | The files that the listing gives, in the order in which a reader takes them. The list can be empty |
| `damage` | Also has `file`, the path of the one file that is damaged |
| `storage` | Present when files are in the archive tier, change or go away after they were listed, may not be read by the program, or are listed without a length or with the length 0 ([Files that change or go away](#files-that-change-or-go-away)). Such a case has no `other_header`. If it has `damage`, that names a file that is not in this list |
| `past_unreadable` | `true`: the program has chosen beforehand that a resume goes past a file that cannot be read. Without this key, it has not ([decision 0076](../../docs/decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)) |
| `other_header` | Present when one file has a header of its own: its path. This file has the documented schema, the `deflate` codec and another sync marker. All other files have the `observed` schema, the `null` codec and one sync marker. Such a case has no `damage` |
| `stopped_at` | As in a stream case, but the event at fault need not be the one after the last that came out. It can be before the start, where the reader only looks at it |
| `new_start` | Present when the read ends with the error of a file: the sequence number at which a new read can start, which the error has to name: one behind the file that failed, or the first one of that file if the numbers begin again there, or `null` if it names none, as for a file in the archive tier, one that storage refuses or one of unknown length ([ITEM-22](../../spec/stream-items.md#what-is-not-an-item)) |
| `failed_file` | Present when the read ends with the error of a file in `storage`: the path of the file that the error has to name |
| `unread` | Present when the error is `offset-not-found`: the files that could not be read to their end, which the error has to name, in the order of `files`. The list can be empty |
| `other_number` | Present when the error is `offset-not-found` and the start has a number: the number of the first event that the reader met with that offset and another number, which the error has to give, or `null` if it met none |
| `other_event` | Present when the error is `position-mismatch`: the `seq`, `offset` and `enqueued` of the other event that the files hold under the checkpoint's number, or of the first one that shows another history ([ITEM-18](../../spec/stream-items.md#gap-items)). The error has to give it, and the checkpoint's event |

`events.json` has an entry for each file, in the same order.

### Starts

`start` is a word, or an object with one key. [ITEM-19](../../spec/stream-items.md#starts-and-resumes) says what each start means:

| `start` | The read starts |
| --- | --- |
| `earliest` | At the earliest event in the files |
| `newest` | After the last event in the files |
| `at_sequence_number` | At the first event with that number or a greater one |
| `after_sequence_number` | At the first event with a greater number |
| `at_time` | At the first event with that time or a later one. The time is in UTC with three fractional digits, or with seven if it is finer than a millisecond |
| `at_offset` | At the event with exactly that offset. The value is the offset, or an object with an `offset` and a `seq`: then the event has to have both ([decision 0119](../../docs/decisions/0119-a-start-at-an-offset-can-carry-the-number.md)) |
| `after_offset` | Right after that event. The value has the same two forms |
| `after_event` | From a checkpoint, after an event that the program has had: its `seq`, `offset`, `enqueued` and `merge_time` |
| `after_undelivered_event` | From a checkpoint, after an event that the program has not had, since an earlier read began right after it: at the newest event or after an offset. It has the event's `seq`, `offset` and `enqueued`, and gives no merge time |
| `at_event` | From a checkpoint, at an event that the program has not had yet: its `seq`, `offset` and `enqueued` ([decision 0066](../../docs/decisions/0066-a-checkpoint-can-hold-a-start.md)) |

### Checkpoints

A checkpoint says where a new read goes on ([decision 0066](../../docs/decisions/0066-a-checkpoint-can-hold-a-start.md), [ITEM-19](../../spec/stream-items.md#starts-and-resumes)). It has the same form as a `start`.

- **Right before the first event,** it is `first_checkpoint`:
  - For a resume from a checkpoint that names an event, that checkpoint.
  - For `newest`, an `after_undelivered_event` with the last event in the files. It is `earliest` if the reader can tell that the files hold no event, and `null` in every other case where it cannot name the last one.
  - For `after_offset`, an `after_undelivered_event` with the event that has the offset, once the reader has found it and can use its sequence number, offset and enqueued time. Until then, it is the start as it was given.
  - For any other start, an `at_event` with the first event, once the reader has found it and can use the same three fields, and if no gap item stands before it. Otherwise it is the start as it was given.

  If the read ends before its first event, with an error or without one, it is the checkpoint at that end.
- **After each event,** it is after that event: an `after_event` with the event's `seq`, `offset`, `enqueued` and `merge_time`. The offset is in `events.json`, also if the case does not ask for offsets, and the others are in the event's line. The cases have no key for this, since nothing in it is new. A gap item does not change the checkpoint.

These are places in the stream and not moments in time. [ITEM-19](../../spec/stream-items.md#starts-and-resumes) says when a reader tells the one before the first event.

**The tests of both libraries compare the checkpoint before the first event and the one after each event.** They also begin each case here again after each of its events. Normally, the rest of the stream follows. In a few cases whose numbers don't rise, something else does, and the tests name what.

### Files that change or go away

`storage` is a list of objects with a `file`, one of `files`, and its `state`:

| `state` | What storage answers | The error |
| --- | --- | --- |
| `changed` | The file has another version than the one that was listed | `file-changed` |
| `gone` | The file is not there | `file-gone` |
| `archived` | The file is in the archive tier. The listing says so already | `file-in-archive-tier` |
| `refused` | Storage refuses the right to read the file: each request for it gets the status 403 | `file-refused` |
| `empty` | The listing gives the length 0. Asked for the file's properties, storage gives the length 0 too, and the ETag of the listing. So the file is damaged | `truncated` |
| `empty-and-changed` | The same, with another ETag than the listing's | `file-changed` |
| `empty-without-an-etag` | The same, without an ETag | `file-length-unknown` |
| `length-unknown` | The listing gives no length. Asked for the file's properties, storage gives none either, and the ETag of the listing | `file-length-unknown` |

A file is `archived` already when it is listed. It is `changed` or `gone` after the listing and before the reader's first request for it. So the reader gets none of the bytes that the listing promised, however large the parts are in which it reads, and however far it reads ahead. The case's folder has the file as it was listed.

In the last four states, the reader asks storage whether the entry is a folder ([ITEM-23](../../spec/stream-items.md#the-partitions-blobs)), and the answer, with the status 200, says that it is none. The length and the ETag in that answer decide ([ITEM-24](../../spec/stream-items.md#requests-to-storage)), and the reader asks for no part of the file. Here the folder has a file with an event, which no reader gets to see. [`testdata/answers/lengths.json`](../answers/README.md#lengthsjson) has more answers of this kind.

The list is not empty, and names each such file once, in the order of `files`. These cases show what a reader does once it knows of the change. That it asks for the listed version only, and compares the version of every successful answer, is for the tests of the storage part ([decision 0072](../../docs/decisions/0072-the-storage-library.md), points 7 and 12).

## Running a case

1. Give the reader the files as the listing of the partition, in the order of `files`. The paths in a case are not in the form of Capture's names, so a test makes a name for each, so that the files come in this order ([ITEM-23](../../spec/stream-items.md#the-partitions-blobs)). If the case has `storage`, the listing still gives those files as they were, and every request for one of them gets the answer that its `state` stands for. A test of the reader's rules alone, with no storage, tells them in place of its bytes that the file has changed, is gone, is in the archive tier, is refused, is empty or has an unknown length. The listing gives the tier too. For an error, the file's name is the one that the test gave it.
2. Open the read with the start and the end that `case.json` asks for, ask for the offsets if `include_offset` says so, and forbid the question to the hub. Choose that a resume goes past files that cannot be read exactly if the case has `past_unreadable`. Hand over the start unchanged: a number as a signed 64-bit integer that was never a floating-point value, a time with all its digits, which the reader rounds, and an offset as text.
3. Go on as with a stream case, [from step 3](../stream/README.md#running-a-case). Here a case can expect a gap item: compare it like every other line. The last event given, which the error names, can be from an earlier file. Only an event that this read has given counts, and not a checkpoint's event that the reader has merely found. With another start than `earliest`, find the event at fault by its number, `stopped_at`: no other event of the case has it.
4. If the read ends with the error of a file, check too that the error names the file that failed, which is `failed_file` if the case has it, that its kind is a file that cannot be used, or for the archive tier, a refusal and an unknown length that somebody has to act, and that it names the number in `new_start`, or none if that is `null`.
5. If it ends with `offset-not-found`, check that the error names exactly the files in `unread`, in this order and by the names from step 1, that it gives their number, and that it reports no answer of the hub. No case has more than 100 such files, where the error's list ends. If the case has `other_number`, check that the error gives that sequence number, or says that there was no such event if it is `null`. If it ends with `position-mismatch`, check that the error gives `files` as the origin, and also the sequence number, offset and enqueued time of the checkpoint's event and of `other_event`, and nothing of their contents. It has the offsets also if `include_offset` is `false`.

## Gap items and errors

[ITEM-18](../../spec/stream-items.md#gap-items) says when each of these comes:

| Reason | Here |
| --- | --- |
| `files-continuity-unproven` | Between two files, if the read goes from one to the other and the numbers rise by more than one |
| `start-unavailable` | At a start at number N, if the reader finds the first event that is due, and no file begins with N or a lower number. `requested` is the number N at which the read is to start. For a start after M, that is M + 1 |
| `files-position-missing` | At a resume, if the files have gone past the checkpoint's event and do not hold it. An event behind a greater number in its file does not count. A resume after an event does not give it if the next event has the very next number and is the first in its file |
| `file-unreadable` | At a resume with `past_unreadable`, in place of the error of a file that can hold the checkpoint's event. At a start at the newest event, if the last event can be in a file that cannot be read. Then both bounds are `null` |
| `position-unproven` | At a resume from an event, if the files hold one with the same number and enqueued time and another offset. The read goes on with it as with the checkpoint's event. This gap item comes before any other. `next_found` is the first event that comes out, or `null` if none does. The first look in the file where the number alone leads does not count such an event ([ITEM-19](../../spec/stream-items.md#starts-and-resumes)) |
| `position-mismatch` | At a resume that does not find the checkpoint's event, if the files hold another event under its number, with another enqueued time, and not behind a greater one in its file, or if they show another history: an event with a lower number, a usable offset and a usable time more than ten seconds after the checkpoint's event. The read then ends with the error of the same name. But if a number in that file does not rise before the reader has met the checkpoint's number or a greater one, the read ends with `sequence-number-not-rising` and has no gap item ([ITEM-19](../../spec/stream-items.md#starts-and-resumes)) |

Each bound has the sequence number and the enqueued time of its event, and not the merge time. If the enqueued time of the later event cannot be used, `next_found` is `null`.

The errors are those of [the stream cases](../stream/README.md#errors). `sequence-number-not-rising` also stands for an event whose number is not greater than that of the last event in an earlier file. `file-changed`, `file-gone`, `file-in-archive-tier`, `file-refused` and `file-length-unknown` come from storage, and so does `truncated` for a file in the state `empty`. Two more come from the start: `offset-not-found` and `position-mismatch` ([ITEM-22](../../spec/stream-items.md#what-is-not-an-item)).

## What the cases do not cover

- **The hub.** Reads that need it are in [`testdata/live/`](../live/README.md).
- **The listing:** its pages, and a listing that fails. Which names count, and in which order, is in [`testdata/names/`](../names/README.md).
- **Storage:** requests that fail, and a file that changes or goes away after the reader has had a part of it. The result then depends on which bytes had arrived ([ITEM-22](../../spec/stream-items.md#what-is-not-an-item)). The same goes for one that is moved to the archive tier by then. A file that a later listing has in another version is missing too: a case has one list of files.
- **That another history stops the question to the hub,** and what a later listing changes: every case forbids the question and has one listing.
- **What is still open for starts:** a start at a time after a file that cannot be read ([ITEM-19](../../spec/stream-items.md#starts-and-resumes), "Open").
- **An older checkpoint without a merge time** for an event that the program has had (MERGE-4). No version of Spruit has written one.
- **A start after the greatest sequence number,** which is an error before the read begins.
- **How a reader is built,** as with the stream cases: a case does not say how the events are divided into batches.
