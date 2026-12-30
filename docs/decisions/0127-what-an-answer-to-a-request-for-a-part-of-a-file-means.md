# 0127. What an answer to a request for a part of a file means

> *Spruit reads a Capture file from storage in parts. This record says exactly when an answer brings the part that Spruit asked for, which of its bytes count if something goes wrong on the way, and what it means if storage refuses. The aim is that no wrong byte gets into an event, and that a sound file isn't taken for one that has changed or gone.*

- **Status:** Superseded in part by [0137](0137-when-memory-runs-out-or-spruit-makes-a-mistake.md), [0146](0146-which-token-a-request-to-storage-goes-out-with.md) and [0154](0154-an-etag-in-quotes-in-the-list-of-files.md)
- **Date:** 2026-12-28
- **Deciders:** Peter Shrosbree
- **Adds to:** [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (points 2 and 4), [0072](0072-the-storage-library.md) (points 4, 7 and 8), [0083](0083-a-capture-file-that-changes.md) (point 1) and [0111](0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md) (points 1 and 2)
- **Supersedes in part:**
  - for an answer with an invalid `Content-Length`: 0070 (point 4), 0072 (points 7 and 8), 0111 (points 1 to 3), [0122](0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md) (point 7) and [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (point 1);
  - for a weak ETag, and for one with unusual characters: 0070 (point 4) and 0111 (point 3);
  - for `BlobArchived` beside a 401 or a status after which Spruit may try again: 0122 (point 7)
- **Issue:** none

No program can read files from storage with Spruit yet, so "Spruit does" means the design.

## Context

**Spruit asks for one range of bytes after the other,** each on the condition that the file still has the ETag from the list of files. That is the mark that storage gives each version. If an answer breaks off, the next try asks only for the missing bytes (0072).

**Older records say what a wrong answer is and what follows from it** (0111). Building the request showed cases that they leave open: a proxy that weakens the ETag, bytes inside a frame, an answer whose end never comes, or a 404 that doesn't say what is missing.

*For example,* Spruit asks for four bytes, and four bytes come. Then the connection breaks before the answer has ended. Was that the whole part? A fifth byte could have followed, and then the answer would have been wrong.

## Decision

### Whether a successful answer is the right one

An answer is wrong if its range is missing or another one, if it names another length of the whole file, or if it brings a byte too many (0111, point 1). If it brings fewer bytes than its right range names, it has broken off, and Spruit may try again. The first four points add to that.

If an answer isn't what Spruit asked for, 0111 holds: the request ends without another try, the program's retry strategy hears that it was answered, somebody has to act, and the error names no number at which a new read could start. Events from earlier answers come out first. But another ETag goes before all that: then the file has changed. Only an invalid `Content-Length` goes before the ETag (point 4). Two older rules stay: a part that was fetched ahead is asked for afresh when it is needed, and a search for an offset passes over the file.

1. **Only the status 206 brings a part.** With any other status of success, the answer isn't what Spruit asked for. Record 0111, point 1, names only 200. An example is 203, with which a proxy says that it has changed something.
2. **An answer with the header `x-ms-structured-body` isn't what Spruit asked for,** whatever the header says. Storage uses it for bytes in a frame with checksums. Spruit never asks for that, and the bytes of the frame aren't the file's.
3. **An ETag of an answer counts only in one form:** its header is there once, with one pair of quotes and nothing around it. Between the quotes stands at least one character, all of them are visible ones of ASCII, and none is a quote. Any other form counts as no ETag, so the answer isn't what Spruit asked for.
   - *That holds for a weak ETag too,* such as `W/"0x8D"`, whether or not the text in the quotes is the listed one. This is one of two exceptions to 0111, point 3 (the other is in point 4): Spruit doesn't say that the file has changed.
   - *In the list of files,* where storage writes the ETag without quotes, the same characters count. If one has others, that is as if the list had given none, and the file can't be read (0072, point 7).
   - *HTTP allows more:* an empty ETag, and some characters outside ASCII. Spruit takes such a one for none too, and not for another version.
4. **Spruit goes by the range that the answer names and by the bytes that come.**
   - The header `Content-Length` isn't compared with the range. But if there is no `Transfer-Encoding`, and `Content-Length` is there and is empty, has anything but digits, has more than 19 digits, or is above 9,223,372,036,854,775,807, the answer counts as one that broke off before its first byte (0093, point 4), whatever its status and its ETag.
   - If the answer doesn't name the length of the whole file, as in `bytes 0-3/*`, that is no fault.
   - The word `bytes` can have small or capital letters. A number has only the digits 0 to 9, and zeros before it change nothing.
   - If the list has given the file's length, Spruit asks for no byte behind it. Then the answer has to name exactly the range that Spruit asked for. Without that length, a range can be shorter because the file ends there (0111).

### Which bytes count

5. **The last byte of a range counts only once the answer is over.** If all bytes have come and the end hasn't, the try has broken off, and each further one asks for the last byte again.
6. **If Spruit stops waiting before an answer has ended, the bytes that have come by then stay, but for that last one.** What comes later changes nothing.
7. **The decoder gets no byte of a part before the request for it is over,** with all its tries. If the request fails in the end, the decoder gets the bytes that count, and the events that are due from them come out before the error (0083, point 1).

8. **If Spruit has found that an answer is wrong, none of its bytes count.** Those of earlier tries stay.

### If storage refuses

9. **The status and the error code say what has happened to the file,** unless the answer's `Content-Length` is invalid (point 4):

   | Answer | What it means | Kind of error (0070) |
   | --- | --- | --- |
   | The error code `BlobArchived`, with any status but 401 and those after which Spruit may try again | The file is in the archive tier | Somebody has to act |
   | The status 412 with any other code, or none | The file has changed | The file can't be used |
   | The status 404 with the error code `BlobNotFound` | The file has gone | The file can't be used |
   | Any other 404 | Storage doesn't say that the file has gone | Somebody has to act |

   The request fails at once then, and the program's retry strategy hears that the try was answered. A 401 speaks of the token and not of the file (0124). In .NET, that is so if the second request that signing in can need is refused too. After one of the statuses of [0085](0085-how-long-spruit-waits-for-storage.md), point 9, such as 503, Spruit may try again, whatever the code is. After any other refusal, somebody has to act, as before. The question whether an entry of the list is a folder keeps its own rule (0122, point 5).

## Consequences

- **A program can notice point 5:** if the end of an answer doesn't come, each further try asks for a single byte, and the strategy is asked before it. If none succeeds, an event that needs this byte doesn't come out.
- **A program can notice point 7:** if the first try breaks off, the first event waits for the further ones too, also if its block is there already. Without a time limit, that can take as long as storage fails.
- **A wrong answer can stay unnoticed.** Spruit sees that an answer has too many bytes when the first of them comes. If the try is over before, the bytes of that answer stay, but for the last.
- **`BlobArchived` beside a 412 counts as a file in the archive tier.** If it has changed in truth, somebody has to look, although a new read could help. In return, no program skips a file that is only archived.
- **A proxy that changes headers can stop a read,** although the bytes are right: with a weak ETag, another status, or a 404 without its code. Somebody has to look at the proxy then. In return, a program gets no number with which it would skip a sound file.
- **An answer with an invalid `Content-Length` is thrown away, although its bytes can be right** (point 4). If a proxy writes such a length into every answer, the read ends with a failed request, but only when the tries are over. If the file has changed or gone, the program doesn't hear of it then. In .NET, Spruit passes over even a refusal that it could read. And HTTP allows a length of more than 19 digits, which Spruit refuses.
- **The specification has these rules** (ITEM-24). [Shared cases](../../testdata/answers/README.md) show points 1 to 4, 8 and 9. The cases for point 5 follow before Rust asks for parts.

**Not settled here:** how large a part is.

## Alternatives considered

- **For point 2, don't look at the header.** A framed answer that comes whole has too many bytes and is refused anyway. But if it breaks off, bytes of the frame would count as the file's.
- **For point 3, take a weak ETag as another version.** That is what 0111 says, word for word. But a proxy could make a sound file look changed, and a program could then skip its events.
- **For point 3, take every ETag that HTTP allows.** No sound file would be refused for a strange one. But a damaged header could make a sound file look changed, and nobody has seen such an ETag from storage.
- **For point 4, compare `Content-Length` too, or insist on the whole length.** Spruit would notice more faults of a proxy. But it would refuse right bytes for something that it doesn't need.
- **For point 4, let .NET take a part with an invalid `Content-Length`, while Rust refuses the answer and may try again.** .NET would throw no right bytes away. But the same answers would give events in one language and an error in the other. And .NET couldn't tell whether the connection was closed or broke.
- **For point 4, let a refusal and another ETag keep their meaning in .NET, also with an invalid `Content-Length`.** Its error would be more exact. But the same answers would give different errors in the two languages. Rust's HTTP client refuses an empty length, or one with anything but digits, before Spruit sees anything of the answer.
- **For point 5, let the last byte count as soon as it comes.** There would be no request for a single byte. But an answer whose end nobody has seen would count as right.
- **For point 6, drop the bytes of an answer whose end Spruit hasn't waited for.** An answer would count only if Spruit has seen how it ended. But the same bytes would be asked for again, and on a slow line a part might never get done.
- **For point 7, give the decoder after each try what that one has brought.** After a try that broke off, some events would come sooner. But it is more code in both languages, for a rare case. To hand the bytes on as they come is no choice: a wrong answer could then give events (0111, point 2).
- **For point 9, let every 404 but `ContainerNotFound` mean that the file has gone.** A program could go on by itself if a proxy had taken the code out. But a wrong address would make sound files look gone.
- **For point 9, let a 412 go before `BlobArchived`.** By HTTP, that status says that the condition didn't hold, so the file would have changed. But the code says something else, and the error could then lead a program past a file that is only archived.
- **For point 9, let `BlobArchived` go before a status after which Spruit may try again, too.** That is closest to 0122, point 7. Microsoft [documents](https://learn.microsoft.com/rest/api/storageservices/blob-service-error-codes) the code with 409 only, so another status beside it comes from a proxy or a fault. But a short fault could then end a read that another try would have saved.
