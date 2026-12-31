# 0181. No question about a name whose last entry is a file

> *Storage's list can name a Capture file more than once, and an entry without a length can be a folder. This record says when Spruit needs no answer from storage about such an entry. Without it, a question that nobody needs could end a read.*

- **Status:** Accepted
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree, by delegation
- **Supersedes in part:** [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (point 4): "If the list has a name more than once, Spruit asks once"; and [0122](0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md) (point 2), by which Spruit asks about each entry without a length above 0
- **Adds to:** [0108](0108-file-names-in-a-listing.md) (point 4)
- **Issue:** none

## Context

**This is only about names that are those of a file of the partition.** Spruit asks about no others. Three older rules meet here:

- If the list gives an entry the length 0 or no length, Spruit asks storage whether it is a folder. A greater length shows that it is a file (0122, point 2).
- If the list has a name more than once, Spruit asks once, and the answer holds for each of these entries that has no length above 0 (0130, point 4).
- Folders are left out first. Then the last entry of a name counts (0108, point 4).

*For example,* a list has a name twice, first with the length 0 and then with 508. By the letter of 0130, Spruit asks. But if the answer is "a folder", only the first entry is left out, and the second one counts. If it is "a file", the second one counts too. So no answer can change what Spruit reads. If storage refuses the question, though, that counts as a file that can't be read (0122, point 5), and the read can end with an error.

## Decision

**If the last entry of a name has a length above 0, Spruit doesn't ask about that name.** That entry is a file, and it counts. If the last entry has the length 0 or none, Spruit asks once, as before.

## Consequences

- **A question that fails can no longer end a read that doesn't need the answer.** Storage also gets one request less.
- **No file can go missing by this.** The rule leaves out a question, and no entry.
- **.NET does this already.** Rust changes with this record.
- **The specification changes with it,** in ITEM-23. Two shared cases show the rule: one where the last entry has a length above 0, and one where it has the length 0.

## Alternatives considered

- **Ask all the same, as 0130 says.** Then .NET would have to change, and a refused question could end a read although its answer could change nothing.
- **Ask, but go on if the question fails.** It would spare the read too, but costs a request for an answer that Spruit then throws away.
