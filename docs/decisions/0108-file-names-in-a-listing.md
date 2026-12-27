# 0108. File names in a listing: what a warning shows, and one name twice

> *If a file's name almost fits Capture's format, Spruit warns. The warning writes the part that fits as it is, and what comes after it escaped and cut. If one listing has the same name twice, that is one file, and its last entry counts.*

- **Status:** Superseded in part by [0111](0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0081](0081-several-capture-files-of-one-second.md) (point 5, the warning that gives the name), [0089](0089-further-files-of-one-second-count-in-every-name-format.md) (point 3) and [0083](0083-a-capture-file-that-changes.md) (point 5, a file in another version)
- **Issue:** none

Spruit lists nothing in storage yet, so "Spruit does" means the design.

## Context

**Whoever can write into the container chooses the names of the files there.** In the name of a file that Spruit reads, a stranger can choose only digits. All else has to be the format that the program gave, or the `_` and `.avro` of an ending. But a name that *almost* fits can hold any text, and the warning about it goes to the log. *For example,* a name can be `25.avro` with a line break behind it and then a line that looks like another log entry. Decision 0081 says that the warning gives the name, and not how.

**A listing comes in pages.** In a container every name is [unique](https://learn.microsoft.com/rest/api/storageservices/naming-and-referencing-containers--blobs--and-metadata). But a proxy or a fault could bring an entry twice. Spruit could then read the file twice, and end the read with the error that the numbers don't rise, though the file is sound.

## Decision

1. **The warning writes the part of the name that fits the format as it is. The rest is escaped and cut.** The rule in full: "The warning writes the part of the name that fits the format as it is. Of the rest it takes the bytes in UTF-8 up to the first `?` or `#`, and at most 32. It writes a tab, a carriage return and a line feed as `\t`, `\r` and `\n`, puts a `\` before `'`, `"` and `\`, and writes every other byte that is not printable ASCII as `\x` with two small hexadecimal digits. If something was left out, the warning says so."
   - The part that fits ends where the filled-in format ends, before any ending and before `.avro`. It is the program's own text, so letters such as `é` in its path stay readable.
   - The 32 bytes are counted before they are escaped. A character of several bytes can be cut in the middle, since each byte is written by itself.
   - What comes after a `?` or `#` could be a signature, as in a signed address.
2. **Some names almost fit in another way: they would fit if a `_` and digits right behind the second were taken out** (0089, point 3). By `…/{Second}/{PartitionId}`, that is `14_1/0.avro`. Beside the format, such a name holds nothing but `_`, digits and `.avro`. So the warning writes it as it is, up to the last whole character within 1,024 bytes. If a name almost fits in both ways, point 1 holds.
3. **If something was left out, the warning has `...` behind the name,** in both cases.
4. **One name twice in a listing is one file, and its last entry counts.** The rule in full: "Folders are left out first. If a listing, over all its pages, then has the same whole name more than once, that is one blob, and its last entry counts, with its version and its tier."

All this holds in .NET and in Rust, with the same result.

## Consequences

- **The end of a long foreign name is not in the log.** The part that fits and the first 32 bytes after it are normally enough to find the file.
- **The code that judges a name has to say more than today:** in which way a name almost fits, and where the format ends in it.
- **Errors that name a file stay as they are** ([CAP-33](../../spec/capture-file.md#errors)). They leave out a name with a control character. For the warning that would not do: the name would be missing just where the warning is about it.
- **Nobody hears of a listing with an entry twice** if the entries are the same, or if the file is not needed. If the last entry names a wrong version, that shows once Spruit needs the file, since it asks storage for exactly that version.

## Alternatives considered

**For the warning:**

- **The whole name escaped, up to 1,024 bytes.** It is simpler. But the program's own letters outside ASCII are hard to read, and a stranger can write about 4,000 characters into the log with each file.
- **No name, only that one almost fits, and in which place.** Nothing foreign gets into the log. But whoever runs the service has to find the file without its name, and decision 0081 would change.
- **To escape only characters that can do harm.** Both languages would need the same list of them, and it grows with Unicode.

**For a name that comes twice:**

- **One file if the entries are equal, and an error if not.** But a file that is replaced while Spruit lists could end a read, if storage ever showed both.
- **An error in both cases.** Every fault would show. But the read would end for something that does no harm.

## References

- [ITEM-23](../../spec/stream-items.md#the-partitions-blobs): the rules in full.
