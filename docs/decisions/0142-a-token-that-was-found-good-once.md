# 0142. A token that was found good once didn't come run out

> *After a "no" of the retry strategy, Spruit goes on with a token for storage that had run out when it came, but fetches a new one if the token was good and has run out since. This record says which of the two it is if one request has found the token good, and another looks at it only after it has run out: it was good.*

- **Status:** Superseded in part by [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md)
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to:** [0133](0133-more-rare-moments-of-a-token.md) (point 7) and [0126](0126-rare-moments-of-a-token-for-storage.md) (points 1 and 2): when a token for storage counts as good, for the look after a "no"
- **Issue:** none

No program can read from storage with Spruit yet.

## Context

After a "no" of the retry strategy, Spruit looks at its token again (0133, point 7). If the token was good and has run out since, Spruit fetches a new one. If it had run out when it came, Spruit goes on with it. That keeps Spruit from fetching again and again when the machine's clock is wrong.

**When does a token come?** For the second fetch of 0124, point 4, record 0126 says it: when "a request that waits for the token first looks at it". Record 0133 doesn't say whether that holds for the look after a "no" too.

*For example,* a request has waited for a token that had run out when it came. Now it waits for the second one, the last that it may fetch at once. That comes with two seconds left. Another request, which didn't wait, looks first, finds it good and uses it. Then the token runs out, and only now does the first request look. It goes on with that token, and the strategy says "no". Had the token run out when it came, since the first request found it so? Or was it good, since the other one has used it?

## Decision

1. **For the look after a "no", a token was good if Spruit has found it good once:** at any look for a request, whether that one had waited for it or not, or when it stored the token in place of a good one (0126, point 2). If it has run out since, Spruit fetches. Each time that a token comes counts by itself, also if the credential gives the very same one again (0133, point 7).
2. **If Spruit has never found it good, it had run out when it came,** and Spruit goes on with it. That is so also if the credential gave it with some time left.
3. **The second fetch stays as it is** (0124, point 4; 0126, point 1; 0133, point 7): each request that waits goes by its own first look, and has it once.

**At the hub, nothing changes.** There, each opening goes by its own look at its own token (0133, point 7), whatever another opening did with it.

## Consequences

- **The credential can be called once more than by the other reading.** In return, no request goes out with a token that has run out, only because another one was quicker. But if that fetch brings no token, the request can end with "no token", as after every such fetch (0133, point 7).
- **The specification follows** in ITEM-24, with the code of 0133, point 7.

## Alternatives considered

- **Go only by the look of a request that waited,** as for the second fetch. Spruit would skip this fetch, and if only the machine's clock is fast, storage may still take the token. But otherwise a request goes out in vain, and another try may need a fetch all the same. It would also have to be said what counts if two requests waited and only one found the token good, if none of those who waited has looked yet, or if all of them have been cancelled.
