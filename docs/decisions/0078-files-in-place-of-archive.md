# 0078. Files in place of archive

> *Spruit reads old events from the files that Event Hubs Capture writes, and called these files together "the archive". In Azure Storage, "archive" is the tier for files that have to be brought back before anybody can read them. From now on, Spruit's word is "files", in its rules, its test data, its documentation and every name that a program sees. Older records keep the old word.*

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0023](0023-naming-rules-for-the-public-interface.md) (one word in point 3), and the names that older records give, as the table below says
- **Issue:** [#29](https://github.com/pcshrosbree/spruit/issues/29)

## Context

Every event comes from one of two sources: a file that Capture wrote, or the hub, *live*. Microsoft calls the feature "Event Hubs Capture" and has no name of its own for the files together. "The archive" was our word.

It clashes with the [archive tier](https://learn.microsoft.com/azure/storage/blobs/access-tiers-overview) of Azure Storage. A file there has to be brought back before anybody can read it. Spruit has rules for just that case ([decision 0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)), so a text could speak of a file of the archive that is in the archive tier. And the reason `archive-unreadable` can stand for a damaged file that is in no archive tier.

Nothing is released yet, so no program depends on the old names. After the first release, they are in other people's programs, logs and dashboards.

## Decision

1. **The two sources of an event are called *files* and *live*.** "The files" are all the Capture files of the partition together. A statement about one of them says "a file" or "a blob". "Capture files" is used where "files" alone is not clear. A hub *without Capture* is one of which the program says so ([decision 0063](0063-a-hub-without-capture.md)). That is not the same as an empty list of files.
2. **These names change:**

   | Where | Until now | From now on |
   | --- | --- | --- |
   | The origin: of an event, at both ends of a mode change, in the error for a mismatch, and on the telemetry page | `archive` | `files` |
   | A reason of a mode change, and of a gap item | `archive-stalled` | `files-stalled` |
   | Reasons of a gap item | `archive-position-missing` | `files-position-missing` |
   | | `archive-continuity-unproven` | `files-continuity-unproven` |
   | | `archive-unreadable` | `file-unreadable` |
   | Metrics | `spruit.archive.quiet` | `spruit.files.quiet` |
   | | `spruit.archive.stalls` | `spruit.files.stalls` |
   | Log events | `archive.quiet` | `files.quiet` |
   | | `archive.stalled` | `files.stalled` |

   All other reasons stay as they are. `file-unreadable` has the singular, since it is about a file that cannot be read, and not about the source as a whole.
3. **In [decision 0023](0023-naming-rules-for-the-public-interface.md), point 3, "files" takes the place of "archive".** The role words are then: files, live, event, partition, group. The rule itself stays. "Files" says nothing about Event Hubs.
4. **"Archive" is left to those whose word it is:** the archive tier of Azure Storage, as in `file-in-archive-tier`; Microsoft's own property names, such as `skipEmptyArchives`; and other kinds of archive, such as a zip file.
5. **Accepted records are not rewritten.** Where a record up to 0077 says "the archive" for a source of events, it means the files, and its names are to be read with the table above. Two links change, in 0059 and 0072, since they lead to a heading that has a new name. The status of 0023 now points here.

## Consequences

- **The options for the source and the source itself have one word:** files first, files only, and an event whose origin is *files*.
- **The rules, the test data and both libraries change together,** in one commit. No event, order or number in the test data changes.
- **The names in the API stay open** until the API is decided. The pages that draft it follow the new word, for example `Origin.Files` and `Files.None`.
- **Brand files stay as they are.** One icon's file name and one picture still have the old word. On the site, the label beside the icon changes.
- **This assumes that other brokers' stored history is files too.** The word is also used in the core, which knows nothing of Event Hubs. If a second connector reads old events from something that is not files, the word needs a new decision.
- **It is a plain word.** "The files" can also mean any files. Where that could mislead, the text says "Capture files".

## Alternatives considered

- **Keep "archive" and define it.** All names could stay. But the clash would stay too, in names that a program uses, and somebody who reads a log line may never have seen the definition.
- **"Archive" in the rules, and "Capture files" in what a user reads.** That is the smaller change. But there would be two words for one thing for good, and a table to go from one to the other. And if the public names said "Capture" too, they would need an exception from decision 0023, which keeps that word out of the core.
- **"History" or "stored".** Neither tells the files from the hub, which stores a history too.
