# 0112. How much of a file's name an error keeps

> *An error names the file that it is about: in its text, and in a field that a program can read. The text shows at most 1,024 bytes of the name. The field isn't shortened for its length: a name of more than 100,000 bytes is left out as a whole. An error that lists several files has places for the first 100, and says how many there were.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0043](0043-the-public-error-for-a-refused-capture-file.md) (point 3) and [0111](0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md) (point 8)
- **Supersedes in part:** [0055](0055-where-a-read-can-start.md) (point 10: the error says which files could not be read)
- **Issue:** none

## Context

**An error about a Capture file has the file's name twice.** It stands in the text, which many programs log. It also stands in a field: `FileName` in .NET, `file_name()` in Rust. Some logging libraries write out all fields of an error too.

**A real name is short, but not every name is real.** Whoever answers in storage's place can send a name with a number of up to 200 million digits at its end (0111, point 5). Point 8 of 0111 therefore cuts the name in the text. It doesn't say what the field holds.

**The longest real names:**

| Where | At most |
| --- | --- |
| [Windows](https://learn.microsoft.com/windows/win32/fileio/maximum-file-path-limitation), a path | About 32,767 UTF-16 units, which is at most about 98,300 bytes in UTF-8 |
| Linux, a path that a program opens | 4,095 bytes |
| macOS, a path that a program opens | 1,023 bytes |
| [Azure Storage](https://learn.microsoft.com/rest/api/storageservices/naming-and-referencing-containers--blobs--and-metadata), a file's name | 1,024 characters, which is at most about 4,100 bytes |

**One error can name many files.** A start at an offset looks for its event in one file after the other. If none has it, the error says which files couldn't be read, since the event can be in one of them (0055). Files in Azure's archive tier are such files, and an ordinary archive can have thousands of them. A listing can bring up to 10 million files (0111, point 5), and nothing limits how many of their names the error holds in memory.

## Decision

### One name

1. **[CAP-33](../../spec/capture-file.md#errors) comes first,** and looks at the whole name. It takes out what could be a secret, or lets no name into the error at all. What it leaves is "the name" in points 2 and 3. The beginning `\\?\` of a Windows path counts as part of it.
2. **The field holds that name as it is, up to 100,000 bytes in UTF-8.** If it has more, the field is empty. It never holds a name that was cut for its length.
3. **The text shows at most 1,024 bytes of it, as 0111 has it,** also if the field is empty because of point 2. In Rust, the form for finding faults (`Debug`) counts as text.

### An error that lists files

4. **The list has a place for each of the first 100 files that couldn't be read,** in the order of the files ([ITEM-23](../../spec/stream-items.md)). The search goes through them in that order too. So .NET and Rust list the same ones, and the shared cases compare them. Points 1 and 2 hold for each name. If one of them leaves a name out, its place stays empty, and no later file moves up.
5. **The error also has the number of all files that couldn't be read,** also if it is 100 or less. The text gives this number and the name of the first file. If CAP-33 lets no name of that file into the error, the text gives the number alone.

## Consequences

- **An empty field has one more reason.** Until now it meant that the name wasn't known, or that it could hold a secret. For the new reason, the text still shows how the name begins.
- **A name in the field can still be shorter than the file's own,** as before: CAP-33 cuts it at the first `?` or `#`.
- **With more than 100 files that couldn't be read, a program can't learn all their names from Spruit.** Neither the error nor the log has the rest. A listing of the container shows which files are in the archive tier, but not which ones are damaged.
- **A log that writes out all fields can get 100,000 bytes from one hostile name,** and about 10 MB from a list of 100 such names. With ordinary names, a full list has about 10 KB.

**Not settled here:** the public names of the list and of the number. No public error lists files yet.

## Alternatives considered

- **Cut the field at 1,024 bytes too.** There would be one form everywhere. But a program that opens a file by a shortened name fails, or in a rare case opens another one.
- **Always keep the whole name in the field.** Then a name with 200 million digits stands whole in a log that writes out all fields.
- **Leave the field empty above 1,024 bytes.** Then a program with a long but real path can't tell from the field which file it was.
- **Keep all names in a list.** Nothing is lost. But with 10 million files, the error alone takes about 1 GB.
- **Keep only the first name of a list.** It is short. But one name doesn't show whether the files lie together, for example all in one month.
- **Limit the list by its size, for example to 1 MB of names.** The most that a log can get is then smaller, and most lists have more than 100 names. But nobody can say beforehand how many.

## References

- [ITEM-19](../../spec/stream-items.md#starts-and-resumes): a start at an offset.
