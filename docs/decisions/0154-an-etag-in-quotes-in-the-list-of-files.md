# 0154. An ETag in quotes in the list of files

> *Storage gives each version of a file a mark, its ETag. In the list of files, it writes the mark without quotes. If one stands in a pair of quotes there, Spruit takes the pair off and reads the file.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md) (point 3, its item on the list of files), that an ETag in the list counts as none if it has a quote: not if the only quotes are one pair around it
- **Makes more exact:** [0072](0072-the-storage-library.md) (point 7): what counts as the ETag that the list gives; and [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (point 1): each ETag counts towards the limit of 400 million characters without its surrounding quotes
- **Issue:** none

No program can read files from storage with Spruit yet.

## Context

**HTTP writes an ETag in quotes.** The answer to a download has them. In the list of files, storage leaves them out: [in our run](../../spikes/results/capture-files-run.md), the list had no quotes, and storage took both forms in the header `If-Match`. That shows what storage did then, and not what it promises.

**Record 0127 allows the same characters in both places,** and a quote is none of them. *For example,* a list names a file with the ETag `"0x8D"`, quotes included. By the record's words, the file has no ETag that counts, so it can't be read. The specification and the shared test cases take the pair off, and so do both libraries.

## Decision

1. **If an ETag in the list of files stands in one pair of quotes, Spruit takes the pair off.** For the limit of 400 million characters (0130, point 1), Spruit counts each listed ETag without its surrounding quotes. What is left has to meet the rule of 0127, point 3: at least one character, all of them visible ones of ASCII, and no quote. Otherwise it counts as if the list had given none.
2. **In the answer to a request for a part of a file, nothing changes:** an ETag counts there only with its pair of quotes (0127, point 3).

## Consequences

- **A sound file is read, whichever of the two forms the list has.**
- **Bytes of two versions are never put together,** as before: Spruit asks for each part on the condition that the file still has the listed ETag, and compares the ETag of each successful answer with it before it uses the bytes (0072, point 7).
- **Neither the specification nor the libraries change.**

## Alternatives considered

- **Let such an ETag count as none, as 0127 has it.** Spruit would accept only the form that we have seen. But if a list ever had quotes, each file whose ETag has quotes would be refused, even if sound.
