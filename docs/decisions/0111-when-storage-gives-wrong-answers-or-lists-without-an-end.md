# 0111. When storage gives wrong answers or lists without an end

> *Azure Storage as we know it does none of this. But whoever answers in its place can: a proxy, a fault or a stranger. If an answer isn't what Spruit asked for, or if a list of files goes round in a circle or is far too long, the read ends with an error that asks somebody to act. A name format that no address can mean is refused at once. An error shows only a limited part of a file's name. And in Rust, the headers of an answer have 30 seconds in all.*

- **Status:** Superseded in part by [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md), [0130](0130-more-exact-rules-for-reading-files-from-storage.md) and [0135](0135-how-far-spruit-goes-to-notice-a-list-of-files-that-goes-back.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0059](0059-a-hubs-settings-are-plain-data.md) (point 4), [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 2), [0072](0072-the-storage-library.md) (points 7 and 8), [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md) (point 2), [0104](0104-rare-moments-of-a-storage-request.md) (point 8) and [0108](0108-file-names-in-a-listing.md)
- **Supersedes in part:** [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (point 3, for Rust); and 0108, the sentence that errors which name a file stay as they are
- **Issue:** none

No reader of Spruit reads files from storage yet, so "Spruit does" means the design.

## Context

**Spruit reads what storage says, and storage can be wrong.** Older records say that some answers are errors. They don't say for all of them what a program should do then, and they put no end to a listing.

*For example,* Spruit asks for one part of a file. A proxy ignores that and sends the whole file, with the status 200. Record 0072 calls this an error. But is the file bad, or does somebody have to look at the proxy?

**A listing comes in pages of up to [5,000 entries](https://learn.microsoft.com/rest/api/storageservices/list-blobs#uri-parameters).** Spruit asks for up to 1,000. Each page says where the next one begins, and each page has a time limit, unless the program has switched it off. The listing as a whole has none.

## Decision

### An answer that isn't what Spruit asked for

1. **If storage answers a request for a part of a file with success, but not with what was asked for, the error says that somebody has to act** (0070, point 2). That is so if the answer:
   - has the status 200, for a whole file;
   - has no ETag;
   - names another range, or none, or another length of the whole file (a range that is shorter because the file ends there is right);
   - brings more bytes than it names.

   If it brings fewer, the download was interrupted, as before (0072, point 8).
2. **Spruit doesn't try that request again,** and the retry strategy hears that it was answered. The file itself can be sound. So the error names no number at which a new read could start behind it. No byte of such an answer is used. Events whose bytes came with earlier answers still come out first.
3. **Another ETag goes first.** If the answer has one, the file has changed, as before (0070, point 4), whatever else is wrong with the answer.

### A listing without an end

4. **If the pages of a listing lead round in a circle, the read ends with an error.** Somebody has to act. Each page names a marker for the next one. If a marker comes again in the same listing, that is a circle, whatever the pages hold. Spruit may notice it only after it has read some pages again, since it doesn't remember all markers.
5. **If a listing brings more than 10 million files of the partition, the read ends with an error.** Somebody has to act. The bound is Spruit's own, and there is no setting for it. A name counts each time that it comes. The same holds if the numbers at the end of these names (`_12` in `14_12.avro`) have more than 200 million digits together.
6. **Pages without a single file of the partition don't end the read.** After each thousand of them in a row, the log says that Spruit is still listing. It can be an ordinary container with very many other files.

### Names

7. **A name format in which a part between two slashes is only `.` or `..` is refused** when the program sets it. The same holds for the part before the first slash. An address with such a name means another file: `a/../b` becomes `b`. After the last slash, `.` and `..` do no harm, since `.avro` always follows.
8. **An error shows at most 1,024 bytes of a file's name,** up to the last whole character. If something was left out, `...` stands behind them and doesn't count. The warning of [0108](0108-file-names-in-a-listing.md), point 2, has the same limit. [CAP-33](../../spec/capture-file.md#errors) comes first and looks at the whole name: if it lets no name into the error, none is there, however long the name is.

### A slow answer, in Rust

9. **In Rust, connecting and all headers of an answer share the first 30 seconds.** Then each piece of the body begins the 30 seconds anew. In .NET, every byte of the headers does so too, as 0093 has it. The HTTP client that Spruit uses in Rust reports the headers only when all of them are there.

## Consequences

- **An archive with more than 10 million files of one partition can't be read from its beginning.** That is about 3 years with a file every ten seconds, or 19 with one a minute. If the format's names sort by time, a program will be able to start later, once the rule for that is settled. With any other format, it can't read that archive.
- **The list of files takes about 400 MB with 10 million ordinary names.** Spruit keeps each file as numbers and not as a text, at about 40 bytes for each. That is worked out, and not measured. Very long numbers at the end of the names take more room, at most about 200 MB.
- **A long listing without a file of the partition looks like a silent read** to whoever doesn't see the log.
- **A very long name with letters outside ASCII can be cut in an error,** although storage allows it. Storage counts [1,024 characters](https://learn.microsoft.com/rest/api/storageservices/naming-and-referencing-containers--blobs--and-metadata#blob-names), and such a letter takes more than one byte.
- **If a server takes more than 30 seconds for its headers, Rust gives the try up, and .NET doesn't as long as bytes come.** Rust can then try again. The events are the same in both, unless every try fails.
- **If a short fault brought the wrong answer, the read has ended all the same,** and the program has to start it again.

**Not settled here:** at which file a start at a time may begin ([ITEM-19](../../spec/stream-items.md#starts-and-resumes)).

## Alternatives considered

- **For a wrong answer: "the file cannot be used".** The error would then name a number behind the file. A program that starts there passes over a file that may be sound.
- **For a circle: no rule.** The read would go on for ever, without an event and without an error.
- **For a long list: an error after 2 million files.** It takes a fifth of the memory. But a busy partition gets there in eight months.
- **For a long list: keep only what is still to be read.** It takes little memory for any archive. But it needs a listing in the order of time, and we haven't seen how Azure orders names over many pages. It can come later.
- **For pages without a file: an error after a thousand.** A container with a thousand such pages in a row couldn't be read at all. That can be a million other files.
- **For a format with `..`: an error at the first such file.** The program would hear of it only in the middle of a read.
- **For slow headers in Rust: an HTTP client of our own.** It would keep one rule for both languages. But connecting, encryption and later the way through a proxy would be our own code.
- **For a long name: such a file doesn't count as the partition's.** Then a file is passed over because of its name's length.

## References

- [ITEM-22, ITEM-23 and ITEM-24](../../spec/stream-items.md): the rules in full.
