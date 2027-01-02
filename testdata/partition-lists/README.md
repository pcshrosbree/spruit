# Small lists of a partition's files

> *Small lists of the Capture files of one partition, each with a start and the stream that a read of files only has to give. A function in Python works the streams out from the rules, and the tests of both libraries run every list in `lists.jsonl`. In each list of `failed-requests.jsonl`, the requests for at least one file are to fail, and those of `failed-blocks.jsonl` are for requests that fail at single blocks of a file. Both libraries run `failed-requests.jsonl`. Rust also runs `failed-blocks.jsonl`, and .NET doesn't yet. The lists are many and small: they look for combinations that nobody thought of.*

The cases in [`testdata/partition/`](../partition/README.md) are few, and somebody wrote each expected stream by hand from the specification. Here it is the other way round: a script chooses the lists, and [`partition_reader.py`](../../spikes/capture-cases/partition_reader.py) works out the streams. For `failed-blocks.jsonl`, [`block_reader.py`](../../spikes/capture-cases/block_reader.py) does that with its help. `partition_reader.py` was written from the specification alone. One rule was mended after the first comparison with a library, because the function had misread the page. It gives what every case in `partition/` says, but for `first_checkpoint`, which it does not work out.

**If a library and a list disagree,** the specification decides, and not the list. There is one exception: the lists of `failed-blocks.jsonl` follow [record 0134](../../docs/decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md), point 6, too, which the specification doesn't have yet. The mistake can be in the library, in the function, or in a sentence that can be read in two ways. Never change a line by hand: mend the function or the specification, and run the script that chose the lists again: [`make_partition_lists.py`](../../spikes/capture-cases/make_partition_lists.py), [`make_failed_lists.py`](../../spikes/capture-cases/make_failed_lists.py) for `failed-requests.jsonl`, or [`make_block_lists.py`](../../spikes/capture-cases/make_block_lists.py) for `failed-blocks.jsonl`.

## A line

`lists.jsonl` has one list in each line, as an object in JSON. Every line stands by itself. The script writes it without spaces, in ASCII and with its keys always in the same order, and the check insists on that:

| Key | Meaning |
| --- | --- |
| `files` | The files in the order of the listing. Each has `blocks` and a `fault` |
| `start` | One kind of start, and what goes with it |
| `items` | What comes out, in order |
| `end` | How the read ends |

**An event in a file** is `[number, time, offset]`. The time is in whole milliseconds since 1970-01-01T00:00:00Z. `null` stands for a time or an offset that cannot be used.

**A `fault`** comes behind the last block. `null` means that the file can be read to its end. An event in it can still be at fault:

| `fault` | Meaning |
| --- | --- |
| `bad-sync-marker` | Damaged. It stands for every damage |
| `limit-exceeded` | A limit of the program's |
| `unsupported-codec` | Refused. It stands in the header, so such a file has no blocks here |
| `file-gone`, `file-changed`, `file-in-archive-tier` | Nothing of the file can be read, so it has no blocks here either |

**A `start`** has one of these keys. It comes first in the object:

| Key | Its value | Beside it |
| --- | --- | --- |
| `earliest`, `newest` | `null` | |
| `at_number` | The number N. A start *after* M is the one at M + 1 | |
| `at_time` | The time, in whole milliseconds | |
| `at_offset`, `after_offset` | The offset | `number`: the number that the start carries, or `null` |
| `after_event` | The checkpoint's event | `merge_time`: the checkpoint's, or `null` for an event that the program has not had. `past_unreadable` |
| `at_event` | The checkpoint's event, which the program has not had | `past_unreadable` |

`past_unreadable` is `true` if the program has chosen that a resume goes past a file that cannot be read.

**An item** is `{"event": [number, time, merge time]}`, or a gap item with its reason in `gap`, the bounds `last_known` and `next_found` as `[number, time]` or `null`, and `requested`, which is the number N for `start-unavailable` and otherwise `null`.

**The `end`** has the `error`, or `null` for a normal end. With an error it also has `last_given`, and the others where they apply:

| Key | Meaning |
| --- | --- |
| `last_given` | The number of the last event that came out, or `null` |
| `file` | The file that the error is about, counted from 0. `offset-not-found` and `position-mismatch` are about no single file, so they do not have this key, `event` or `new_start` |
| `event` | The number of the event at fault, or `null` if the file itself is |
| `new_start` | The number at which a new read can start, or `null` |
| `unread` | For `offset-not-found`: the files that could not be read to their end, counted from 0, in the order of `files` |
| `other_number` | For `offset-not-found`: the number of the first event with that offset and another number, or `null` |
| `other_event` | For `position-mismatch`: the other event, or the one that shows another history |

## Lists in which a file fails when it is asked for

`failed-requests.jsonl` has the same form, with two more keys. Both libraries run these lists. .NET plays `time_over` only where the list ends with `request-failed` and without an item. The lists for requests that fail at single blocks have [a page of their own](failed-blocks.md).

| Key | Where | Meaning |
| --- | --- | --- |
| `fails` | Last in a file | What the requests for the file do. `[0]`: every one fails. `[0,null]`: the first fails, and the others work. `[0,0,null]` and `[0,0,0,null]`: the first two or three fail, and the others work. A file without the key answers at once |
| `time_over` | Behind `start` | The file, counted from 0, at which the time that the search shares is over |

- **A failure here is one that another try could have helped,** and the tries within that request are over. It comes before any block of the file, and before its `fault`.
- **Each file has one row of answers for the whole read.** It moves on by one with each request that the reader needs an answer to: in the search, in the read behind it, and in the search for a new start. Once a request has worked, the file is there, and the row stays where it is. *A request sent ahead* uses up no answer and starts no shared time if it fails before the reader needs the file. If the reader comes to need the file while that request is under way, it is a request like any other: it uses up an answer, and if it fails, the failure counts.
- **A file can have `fails` though nobody needs it.** Then nothing fails, and the stream is that of a list without the key. Such a list shows a reader that asks for too much, but only if that changes its stream.
- **`time_over` counts from the first failure on.** Once the search has met one, the time is over when it next asks for this file, just before that request: the request gives nothing any more, and the read ends without an event and with the error of the first failure. A visit before the first failure uses nothing up. If nothing has failed yet, or if the search never comes to the file, the key does nothing. Behind the search it does nothing either.
- **The error is `request-failed`,** with the `file`, and with `event` and `new_start` as `null`.

## Running the lists

Read each list with an end, `caught-up`, and forbid the question to the hub. If a test needs real Capture files, both languages make the same ones:

| In the list | In the file |
| --- | --- |
| A number | The record's `SequenceNumber`. Some lists have the greatest one, so never read it as a floating-point value |
| A time | The annotation `x-opt-enqueued-time`, as a `long`. For `null`, the record does not have it |
| An offset of `null` | An empty text |
| `blocks: []` without a fault | One block without events. A header alone would be a file that is cut off |
| An empty block | A block without events |
| `bad-sync-marker` | One more block behind the last, with one event whose number no list has, and a wrong marker behind it |
| `limit-exceeded` | One more block, with more records than the limit. The limit is 8 records in a block, since no list has a block of more than 5 |
| `unsupported-codec` | Another codec's name in the header |
| `file-gone`, `file-changed`, `file-in-archive-tier` | The storage of the test answers so |

## How the lists are chosen

Some are written by hand, for places where a reader can go wrong. The others are drawn from a fixed seed, 200,000 of them. Of those, the script keeps the shortest one for each way through the rules, and up to twelve, the shortest, that notice each rule that [`check_partition_lists.py`](../../spikes/capture-cases/check_partition_lists.py) breaks with `--break`.

Those in `failed-requests.jsonl` are chosen in the same way, from 60,000 drawn ones. There the way through the rules counts only what the rules say about a failed request, and [`check_failed_lists.py`](../../spikes/capture-cases/check_failed_lists.py) breaks those rules.

`just spikes-cases-check` checks that the function gives what each list says, and what each case in `partition/` says but for `first_checkpoint`. It does not choose the lists again.

## What the lists do not show

- **That the rules are right.** The function and both libraries follow the same specification. If a sentence there is wrong, all three are wrong in the same way.
- **That the text is clear.** If a sentence can be read in two ways, all three can have taken the same one by chance. No list shows that.
- **A start at a time behind a file that cannot be read,** or behind an earlier file with an event that such a search cannot use. [ITEM-19](../../spec/stream-items.md#starts-and-resumes) leaves open which files such a start can do without ([#10](https://github.com/pcshrosbree/spruit/issues/10)). So those lists are left out.
- **Every kind of damage.** `bad-sync-marker` stands for all of them, and one refused codec for a refused schema. The cases in [`capture/`](../capture/README.md) show the others. The lists do not say at which byte of a file a fault stands.
- **Every way in which a request can fail.** In `lists.jsonl` none fails. In `failed-requests.jsonl`, a request for a file can fail before the file has answered. There, no list has a file that answers once and fails later, or a failure behind some of a file's blocks: that is what `failed-blocks.jsonl` is for. No list anywhere has a failed request for a listing or a folder. Nor do they show the tries within one request, a wait, a right that storage refuses, or how often a reader asks. A file has gone or changed before the first request, or it has not.
- **The shared time that is over at a file which the search already had.** The rules leave open whether a reader asks for such a file again. So those lists are left out.
- **How long the shared time is, or that a later failure does not start it anew.** `time_over` only says where it is over, and always at the first request for that file after the first failure. That the time is over at a later one, no list shows.
- **The offset of an event that came out.** The lists have offsets in the files and in the start, but an item has only the number and the times.
- **Which of several failed requests of one file gives the error.** By the rules it is the last one, but these lists only name the file.
- **A lack of memory,** a cancellation, or a consumer that stops reading.
- **Names and folders.** The files come in their right order. The cases in [`names/`](../names/README.md) show how a reader finds it.
- **The hub.** Every read uses files only and has an end.
- **What is in an event.** An event here has a number, a time and an offset, and no body and no properties.
- **Which checkpoint a stream has before its first event,** and a start after the greatest sequence number, which is an error before the read begins.
- **Large files and long lists.** No block has more than 5 events, and no list more than 6 files.
