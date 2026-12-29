# 0135. How far Spruit goes to notice a list of files that goes back

> *Storage gives its list of files in pages, and a page can lead back to one that Spruit has read already. That is an error. This record says how surely Spruit notices it: always in the first 100,000 pages. After that, it notices each circle that stays the same.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0111](0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md) (point 4), that the read ends with an error whenever a marker comes again. After the first 100,000 pages, one that comes again can pass unnoticed if storage changes its answers
- **Issue:** none

No program can read files from storage with Spruit yet.

## Context

**Each page of the list** names a marker for the next one. *A page's marker* is the one that it names, and not the one by which it was asked for. If a marker comes again, that is an error (0111, point 4). But a list can lead back to a page, get another answer there, and end. What should have come after may then be missing, and nobody hears of it.

*For example,* the markers come as a, b, c, d, e, b. The page at b, asked for a second time, now says that it is the last one. Storage has then given two different answers for b, and the list ends. This takes a fault in storage, or in something that answers in its place. We have never seen it.

If events are missing between two files, the numbers jump, and a gap item warns. After the last file, there is no such check.

## Decision

1. **Spruit notices each marker that comes again in the first 100,000 pages of a list,** also if the list then ends. It keeps a fingerprint of 64 bits of each marker, with a random key of its own for each list, which nobody outside the process knows. So someone outside the process can't reliably choose two different markers with the same fingerprint.
2. **After that, it goes on with less.** It adds no more fingerprints, but still compares each new marker with those that it has. Of the later pages it remembers one marker at a time, in full: first that of page 100,001. Its length is bounded, since the size of a page is ([0072](0072-the-storage-library.md), point 10). It replaces it after 1, 2, 4, 8 and so on further pages, so with those of pages 100,002, 100,004 and 100,008. It also compares each marker with the one by which its own page was asked for. A new marker is compared before it can take another one's place. So it finds each circle that stays the same. *For example,* page 100,001 names the marker of page 50,000 again, and then the list ends: that is noticed. If storage changes its answers, a marker of a later page can come again unnoticed. *For example,* pages 100,001 to 100,005 name a, b, c, d and b, and the next page ends the list.
3. **Neither a marker nor its fingerprint goes into a log or an error,** since a marker can hold a file's name.

## Consequences

- **The fingerprints take at most about 5 MB for a list,** with the table that holds them. Two different markers can have the same one, and then a sound list ends with an error. If different markers have independent, uniformly distributed fingerprints, the chance is about 3 in a million million for 10,000 pages, and about 1 in 3,700 million for 100,000. Each further 100,000 pages of a sound list add about 1 in 1,800 million.
- **A page that wrongly says "I am the last one" stays unnoticed** if no marker comes again.
- **The specification follows** in ITEM-24, with the code.

## Alternatives considered

- **One marker at a time for every list.** It takes hardly any memory. But a list that leads back and then ends would mostly go unnoticed, and the last files could be missing without a word.
- **Drop the fingerprints after 100,000 pages.** A list that then goes back to an early page and ends would go unnoticed.
- **Keep every marker in full.** It would notice each one. But the memory would have no bound. With a bound, a sound list could end with an error only because it is long.
