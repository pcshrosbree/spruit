# 0122. Control characters in a name format, and how Spruit knows a folder

> *A program gives Spruit the format of the names of Capture's files. A format with a control character, such as a line break at its end, is refused at once. And an entry in storage's list that could be a folder is asked about before Spruit reads it. It is a folder only if storage says so in the one way that Spruit knows. Anything else is a file to Spruit, so that no file is left out without a word.*

- **Status:** Superseded in part by [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md), [0130](0130-more-exact-rules-for-reading-files-from-storage.md) and [0181](0181-no-question-about-a-name-whose-last-entry-is-a-file.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0059](0059-a-hubs-settings-are-plain-data.md) (point 4), [0081](0081-several-capture-files-of-one-second.md) (point 6), [0111](0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md) (point 7) and [0120](0120-how-spruit-reads-storages-answers.md) (points 1 and 8)
- **Supersedes in part:** [0120](0120-how-spruit-reads-storages-answers.md) (points 1 and 7, on a length written `-0`)
- **Issue:** none

No reader of Spruit reads files from storage yet, so "Spruit does" means the design.

## Context

**A name format can hold a character that nobody sees.** *For example,* a program reads the format from a file, and a line break comes along at its end. Storage has no file with a line break in its name: Microsoft says that [control characters such as U+0000 to U+001F are not allowed](https://learn.microsoft.com/rest/api/storageservices/naming-and-referencing-containers--blobs--and-metadata) there. So Spruit would find no file, and warn only that it found none. Older records refuse other characters (0059), and a part before a slash that is only `.` or `..` (0111).

**The two languages would also ask for different files.** In .NET, the address of a name with a line break means that name. In Rust, the library that makes addresses leaves tabs and line breaks out, by its source. The address then means another file.

**An account can have real folders,** if it is one for Data Lake Storage. Its list then holds the folders beside the files. Decision 0081 says that a folder is no file, whatever its name. It doesn't say how Spruit knows one. In [our run](../../spikes/results/data-lake-run.md#captures-files-in-data-lake-storage-gen2), a folder could have the name of a Capture file, and its length was 0. The list named its kind in a field that the storage libraries don't hand on.

## Decision

1. **A name format with a control character is refused** when the program sets it. These are the characters of Unicode's category Cc: U+0000 to U+001F, and U+007F to U+009F. It is the set by which a name with such a character stays out of errors ([CAP-33](../../spec/capture-file.md#errors)). It doesn't matter where in the format one stands. Spruit doesn't cut it off, and the error says what is wrong without repeating the format, as 0059, point 5, has it.
2. **Spruit asks storage about an entry before it reads it, if two things hold:** its name is that of a file of the partition, and the list gives it the length 0 or no length. A greater length shows that it is a file.
   - The question is a request for the entry's properties, with the tries and limits of a request for a part of a file. To the retry strategy it is `ReadFile`, as [0094](0094-names-for-retries-and-the-waits-that-spruit-brings-along.md) has it.
   - An entry without a length is asked about because it could be a folder (0081), and because a list may leave the length out (0120, point 1).
3. **The entry is a folder if the answer has the header `x-ms-resource-type` once, with the value `directory`.** Microsoft [documents this header](https://learn.microsoft.com/rest/api/storageservices/get-blob-properties#response) for accounts with such folders: it says `file` or `directory`, from version 2020-10-02 of storage's interface on. Both libraries ask with a later one. Capital letters make no difference. A folder is left out without a word, as 0081 has it, and before names that come twice are put together ([0108](0108-file-names-in-a-listing.md), point 4).
4. **After any other answer with the status 200 it is a file:** if the header is missing, comes twice, or has the value `file` or one that Spruit doesn't know. An ordinary account has no such header.
5. **If the question itself fails, that is as if the file couldn't be read.** So is any other status of success. After a 404, the file has gone since it was listed (0070).

Points 1 to 5 hold in .NET and in Rust, with the same result.

6. **A length of zero that is written with a minus sign, `-0`, is left to each library.** It joins the list in 0120, point 7: a library may take it as 0 or refuse the page. By 0120, point 1, it is 0, and .NET reads it as 0. In Rust, the storage library refuses the whole page by itself. No file is missed either way, since a refused page ends the read. As far as we know, Azure writes no such length.
7. **A file counts as archived if the list gives its tier as `Archive`, letter by letter.** That is how Microsoft [writes it](https://learn.microsoft.com/rest/api/storageservices/list-blobs). With any other word, or none, Spruit tries to read the file. If storage then refuses with the code `BlobArchived`, the file counts as archived too. This holds in .NET and in Rust.
8. **A page's declaration, if it has one, names version 1.0 of XML.** With any other version, the page is unreadable, in .NET and in Rust.

## Consequences

- **A slip in the format shows at once,** and not as a list without files.
- **A program that reads its format from a file has to cut off the line break itself.**
- **A folder that Spruit takes for a file is noticed,** since it can't be read: mostly the read ends with an error (0070). A file that it took for a folder would be missing without a word. So point 4 decides every doubt for the file.
- **If somebody puts a folder in a file's place after the listing,** Spruit sees only the folder and leaves it out. A file of 0 bytes had no events in it.
- **The question costs one request for each such entry.** They are rare: even an empty Capture file has a few hundred bytes, and none of the 38 folders that Capture made in our run had the name of a file.
- **Spruit never asks about an entry in whose name a part before a slash is only `.` or `..`.** No format that it takes gives such a name (0111, point 7).
- **For a file of 0 bytes with the name of a Capture file, nothing changes:** it is no whole Capture file, and can't be read.
- **Whoever has files under a format with one of the characters U+007F to U+009F can't read them with Spruit.** Of these, Microsoft's page names one as forbidden and advises against most others.
- **The specification follows** (ITEM-23 and ITEM-24), with shared cases for formats and for this header.

## Alternatives considered

**For the format:**

- **Take it, and end the read at the first file with such a name.** By Microsoft's page, there is no such file. So the program would never hear of the slip.
- **Take it, and make the right address in both languages.** In Rust, that would be code of our own for addresses, for files that can't exist.
- **Cut off spaces and line breaks at the ends.** The slip would do no harm. But Spruit would then use another text than the one it was given, which 0059, point 5, rules out.

**For the folder:**

- **Read the kind in the list.** No further request. But the libraries don't hand that field on. Spruit would have to read it itself in both languages, and match it with the library's entry by its place in the page. It would have to compare the number of entries and their names too, so that no entry gets the kind of its neighbour.
- **An error if the header has a value that Spruit doesn't know.** The error would name the cause better. An entry of 0 bytes can't be read either way. But a sound file would be refused too, if the list only lacked its length.
- **Never ask, and take an entry of length 0 for a folder.** No further request. But a damaged file of 0 bytes would be left out without a word.

**For the length `-0`:**

- **Take only the digits 0 to 9, in both languages.** They would agree. But `+7`, or a 7 with a space beside it, would then make a page unreadable too, and both take these today.
- **Refuse `-0` alone, in .NET too.** They would agree, for one small check in .NET. But .NET would then refuse a page that it can read, for a form that nobody writes.
- **Have Rust take it as 0.** Spruit would have to change the page's bytes before the library reads them.

**For the tier:**

- **Take `Archive` in any case of letters.** Another spelling would then cost no further request. But nobody has seen one.

**For the version of XML:**

- **Leave a page that names version 1.1 to each library.** No code would change. By [XML 1.0 itself](https://www.w3.org/TR/xml/#sec-prolog-dtd), a reader takes such a page as one of version 1.0. But .NET refuses it and Rust takes it, so a read would go on in one language and end in the other.
