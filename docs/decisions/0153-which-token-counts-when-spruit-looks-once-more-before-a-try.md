# 0153. Which token counts when Spruit looks once more before a try

> *Before a try goes out to storage, Spruit can look at its sign-in token several times: at first, after each wait that the program's retry strategy has granted, and after each "no". If the token has run out, one rule now says for every look but the first whether Spruit fetches a new one. And a request has one second fetch for all looks before a try together. That holds for an opening at the hub too.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree
- **Supersedes in part,** for storage, and point 2 for the hub too:
  - [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (point 5) and [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (point 6), that Spruit fetches a new token after a granted wait whenever the held one has run out: not if nobody has found it good (point 1);
  - [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md) (point 3), that after a refusal, a request fetches also if Spruit holds a newer token that has run out: after a granted wait, not if nobody has found that one good (point 1);
  - [0133](0133-more-rare-moments-of-a-token.md) (point 7) and [0152](0152-when-the-old-token-runs-out-around-an-early-fetch.md) (point 1, and its consequences), that a request has a second fetch each time that it waits for a token before a try, and that the look after a granted wait has one of its own as long as the strategy hasn't said "no" to the try (point 2);
  - [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (point 4), [0126](0126-rare-moments-of-a-token-for-storage.md) (point 1), 0142 (point 3) and [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md) (point 2), that a token which has run out when it comes is fetched once more, also for a request that joins late: not if the request has had its second fetch for this try already (point 2);
  - at the hub, [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (points 4 and 18), that Spruit has a valid token before an opening: not if the opening has had its second fetch for this try, and the next token has run out when it comes (point 2);
  - for storage, 0133 (point 7), [0142](0142-a-token-that-was-found-good-once.md) (point 1) and 0152 (point 1), that after a "no", a token which was good and has run out is a reason for a fetch, also if the request has had its second one: not as a request comes back from a fetch (point 3)
- **Settles** what 0152 (point 1) leaves open: whether a second fetch after a granted wait uses up the one after a "no" (point 2), and what counts if another request was quicker to look at the token of a request's own second fetch (point 3)
- **Makes more exact,** in Rust: 0132 (point 3), "once each time that it waits for a token" (point 4)
- **Issue:** none

A *good* token is one that has not run out by the machine's clock and that Spruit still holds for use. Spruit *has found a token good* as 0142 says it. The *second fetch* is the one of 0124, point 4, for a token that has run out when it comes. A "no" means that the strategy's `MaySend` holds the try back. No program can read from storage with Spruit yet.

## Context

**Before a try, Spruit looks at the token that it holds several times:** before it asks the strategy how long to wait, after the wait, and after a "no" again. After a "no", a token that has run out is no reason for a fetch if nobody has ever found it good (0133, point 7; 0142). After a granted wait, record 0090, point 5, only says that Spruit fetches if the token runs out during the wait.

*For example,* request A has a token that had run out when it came, also after its second fetch. The strategy grants a wait. Meanwhile, request B brings a newer token, which had run out when it came, too, and nobody has found it good. After the wait, does A go on with that one, or fetch again?

## Decision

Point 2 is for storage and for the hub, where it is about an opening and its own token. The others are for storage alone.

1. **If the token that Spruit holds has run out at the look after a granted wait, the same rule says whether the request fetches as after a "no"** (0133, point 7; 0142):
   - If Spruit has found it good once, the request fetches.
   - If Spruit has never found it good, the request goes on with it, also if another request has brought it.

   A token that has just come for this request can still need its second fetch (point 2). If Spruit holds none, the request fetches, as before. When Spruit renews a good token early stays as it is (0107, points 1 and 6; 0133, point 7).
2. **A request has one second fetch for each try,** even if it waits for a token several times before that try, and whether the strategy has granted a wait or said "no" in between. When it is due, 0152, point 1, says for storage, and 0133, point 7, for the hub. In the next try, the request has one again. All this is about the looks before a try. What holds for a token that is asked for in the middle of one (0090, point 6) stays as it is. If a request joins only at another one's second fetch, its own remaining chance stays as it was.
3. **Once a request has had its second fetch, it goes on after each further fetch with the token that Spruit holds then, good or run out.** That is so for the second fetch itself too, before a "no" (0144, point 3) and after one, and also if some request has found that token good before it ran out.
   - *If Spruit holds none,* since storage has refused it, the request fetches (0144, point 3).
   - *If the fetch has brought no token,* 0144, point 1, holds as before.
   - *At the next look before `MaySend`,* a token that was good and has run out is a reason for a fetch again, by point 1.
4. **In Rust, if the runtime of a fetch ends, and Spruit holds no good token, a request can fetch anew once at each look before a try.** A look and the second fetch that follows it share that one chance.

**At the hub, nothing else changes.** An opening goes by its own look at its own token (0133, point 7; 0142). So it doesn't matter there what others have found, and points 1 and 3 have no case. What holds in Rust if a runtime ends stays open for the hub (0132, point 3).

## Consequences

- **A request can go out with a token that has run out where one more fetch could have brought a good one** (points 2 and 3). If storage refuses it with the status 401, 0133, point 8, can let the request try once more.
- **The specification follows** in ITEM-24 and ITEM-25, and the shared cases with it, with the code.

## Alternatives considered

- **For point 1, go on only if it is still the very token of the last look, and had run out then already.** That is what both libraries do today. The request fetches if another one has brought a newer token that has run out. But there would be two rules for looks that differ only in what the strategy has said.
- **For point 2, a second fetch of its own after a granted wait, as 0133 has it.** The credential gets one more chance to give a good token. But a request has to count for two looks, and a record has to say which count holds after a "no".
- **For point 3, let 0142 hold there too.** The request would fetch once more, since the token was good, and the next one may be good for longer. But if others are quicker each time, it fetches again and again. And before a "no", it doesn't fetch there (0144, point 3).
- **For point 4, once for each try.** It is shorter to say, and bounds these fetches also if the strategy holds the try back for long. But a second loss, however much later, would end the request with "no token" if Spruit holds no good one then.
