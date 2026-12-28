# Name cases

> *Which names in a listing are Capture files of a partition, in which order the reader takes them, which name formats Spruit refuses, how a warning writes a name that almost fits, and how much of a long name an error keeps. The cases hold names alone and no files, so a test needs no storage. All names are invented. The tests of both libraries run `files.json`, `formats.json` and `errors.json`.*

They show [ITEM-23](../../spec/stream-items.md#the-partitions-blobs) and, for errors, [CAP-33](../../spec/capture-file.md#errors). [`check_name_cases.py`](../../spikes/capture-cases/check_name_cases.py) checks them against an implementation of these rules in Python, and `just spikes-cases-check` runs it.

## Files

`files.json` is a list of cases. Each is one partition and one listing.

| Key | Meaning |
| --- | --- |
| `name`, `description` | What the case is called, and what it shows |
| `wrong_reader` | Mistakes that the case catches, in words |
| `format` | The name format. Without this key, it is Capture's default |
| `namespace`, `hub`, `partition` | What the format is filled in with |
| `listed` | The names as the listing gives them |
| `read` | Present in some cases: the files from which the stream has already yielded events. The others in `listed` are new |
| `files` | The files of the partition, in the order of ITEM-23, with those in `read` |
| `almost` | The names that almost fit, in any order. The reader warns about each |
| `late` | Present with `read`: the new files that come before one in `read`. They are in the order of `files`. The reader leaves them out and warns ([ITEM-22](../../spec/stream-items.md#what-is-not-an-item)) |

A name in `listed` that is in neither `files` nor `almost` is passed over without a word.

## Formats

`formats.json` is a list of formats, each with a namespace and a hub.

| Key | Meaning |
| --- | --- |
| `format`, `namespace`, `hub` | What the program sets |
| `description` | Why the format is clear, or why not |
| `refused` | Whether Spruit refuses it |
| `shared` | Present if the format is refused because of a name that two sources can share: such a `name` that belongs to both of the `sources`, each a hub and a partition, with the hub of the case first. In some cases, the name fits the second source only with a number behind the second, where it does not count for a reader. It is an example. A library need not find the same one |

## Warnings

`warnings.json` is a list of names that almost fit, each with the text that the warning has to hold ([decision 0108](../../docs/decisions/0108-file-names-in-a-listing.md)). No library writes such a warning yet, so only the script reads this file so far.

| Key | Meaning |
| --- | --- |
| `name`, `description`, `wrong_reader`, `format`, `namespace`, `hub`, `partition` | As in `files.json` |
| `listed` | One name, as the listing gives it |
| `warning` | The name as the warning writes it |

## Errors

`errors.json` is a list of names, each with what an error about a file of that name keeps of it ([decision 0112](../../docs/decisions/0112-how-much-of-a-files-name-an-error-keeps.md)).

| Key | Meaning |
| --- | --- |
| `name`, `description`, `wrong_reader` | As in `files.json` |
| `file` | The file's name |
| `field` | The name in the error's field, or `null` if the field is empty |
| `text` | The name as the error's text shows it, or `null` if the text shows none. A `...` for what was left out belongs to it. What stands around it in the text is each library's own |

A long name is given as a list of pieces, each a text and how often it comes: `[["a", 1024], ["...", 1]]` is 1,024 times `a` and then three dots.

## What the cases do not cover

- **How often the reader warns:** once for each name in a stream, and for a limited number of names.
- **Folders** that a listing gives as entries.
- **A name that a listing has twice.** Its last entry counts, with its version and its tier. The cases hold names alone.
- **Several listings:** a file that goes away after it has given events, and the order of names over several pages.
- **An error that lists files:** see `unread` in [the partition cases](../partition/README.md#a-case).
- **What the reader does with the files:** see [the partition cases](../partition/README.md).
