# Name cases

> *Which names in a listing are Capture files of a partition, in which order the reader takes them, and which name formats Spruit refuses. The cases hold names alone and no files, so a test needs no storage. All names are invented. The .NET tests run them; the Rust ones don't yet.*

They show [ITEM-23](../../spec/stream-items.md#the-partitions-blobs). [`check_name_cases.py`](../../spikes/capture-cases/check_name_cases.py) checks them against an implementation of that rule in Python, and `just spikes-cases-check` runs it.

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

## What the cases do not cover

- **How often the reader warns:** once for each name in a stream, and for a limited number of names.
- **Folders** that a listing gives as entries.
- **Several listings:** a file that goes away after it has given events, and the order of names over several pages.
- **What the reader does with the files:** see [the partition cases](../partition/README.md).
