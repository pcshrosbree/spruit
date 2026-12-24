# Partition cases

> *The Capture files of one partition, each case with the stream that a reader has to give for them, shared by the .NET and Rust implementations. The events are invented and the expected streams are written by hand from the specification. No reader of several files exists yet, so none has been tried on these cases.*

The cases in [`testdata/stream/`](../stream/README.md) read one file. These begin where one file ends: what a reader does as it goes from one file to the next, and what comes out if a file between them is empty or damaged. Reads from another start than the earliest event, resumes,
and files that change or go away during a read are to follow ([#19](https://github.com/pcshrosbree/spruit/issues/19)).

## A case

A case has the form of [a stream case](../stream/README.md#a-case), and the same script makes its Capture files, if it has any. What differs:

| Key in `case.json` | Meaning here |
| --- | --- |
| `read` | `files-only`: a read of the partition that uses its Capture files alone ([decision 0053](../../docs/decisions/0053-which-source-a-read-uses.md)) |
| `start` | `earliest`: the earliest event in the files ([ITEM-19](../../spec/stream-items.md#starts-and-resumes)) |
| `until` | `caught-up`: the read ends when it has given what the files hold ([decision 0064](../../docs/decisions/0064-a-read-can-end-when-it-has-caught-up.md)) |
| `asks_hub` | `false`: the program forbids the question to the hub, so the reader knows of no event but those in the files |
| `files` | The files that the listing gives, in the order of their windows. The list can be empty |
| `damage` | Also has `file`, the path of the one file that is damaged |
| `other_header` | Present when one file has a header of its own: its path. This file has the documented schema, the `deflate` codec and another sync marker. All other files have the `observed` schema, the `null` codec and one sync marker. Such a case has no `damage` |
| `new_start` | Present when the read ends with an error: the sequence number at which a new read can start behind the file that failed, which the error has to name, or `null` if it names none ([ITEM-22](../../spec/stream-items.md#what-is-not-an-item)) |

`events.json` has an entry for each file, in the same order.

## Running a case

1. Give the reader the files as the listing of the partition, in the order of `files`. The paths in a case are not in the form of Capture's names, so a test makes a name for each that sorts in this order. For an error, the file's name is the one that the test gave it.
2. Open the read with the start and the end that `case.json` asks for, ask for the offsets if `include_offset` says so, and forbid the question to the hub.
3. Go on as with a stream case, [from step 3](../stream/README.md#running-a-case). Here a case can expect a gap item: compare it like every other line. The last event given, which the error names, can be from an earlier file. If the read ends with an error, check too that the error names the file that failed, that its kind is a file that cannot be used, and that it names the number in `new_start`, or none if that is `null`.

## Gap items and errors

The only gap item here is the one between two files, with the reason `archive-continuity-unproven` ([ITEM-18](../../spec/stream-items.md#gap-items), "From blob to blob"). Each bound has the sequence number and the enqueued time of its event, and not the merge time. If the enqueued time of the later event cannot be used, `next_found` is `null`.

The errors are those of [the stream cases](../stream/README.md#errors). `sequence-number-not-rising` also stands for an event whose number is not greater than that of the last event in an earlier file.

## What the cases do not cover

- **The listing:** its order, its pages, names of another format, and a listing that fails.
- **Storage:** requests that fail, files that are gone or have changed, and the archive tier.
- **How a reader is built,** as with the stream cases: a case does not say how the events are divided into batches.
