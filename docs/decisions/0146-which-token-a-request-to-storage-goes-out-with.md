# 0146. Which token a request to storage goes out with

> *A request to storage goes out with the sign-in token that Spruit holds, also if the request had waited for another one. As it goes out, Spruit notes in one look whether that token was still good. If it wasn't, and storage refuses it, the request may try once more with a good one.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part,** for storage:
  - [0133](0133-more-rare-moments-of-a-token.md) (point 8): that the next try goes out with the good token that Spruit holds as it prepares that try. It goes out with the one that Spruit holds as the try goes out (point 1);
  - if Spruit had already marked the token as refused, because of another request, when this try went out (point 3):
    - [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (point 1), that in Rust a request ends after any 401;
    - [0085](0085-how-long-spruit-waits-for-storage.md) (point 9) and [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md) (point 9), that a 401 of storage fails at once, and that somebody has to act then;
    - [0072](0072-the-storage-library.md) (point 3), [0086](0086-a-program-can-bring-its-own-retry-strategy.md) (point 6), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (point 16) and [0120](0120-how-spruit-reads-storages-answers.md) (point 11), on a wait that storage names: one that comes with this 401 doesn't count;
    - [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (point 7), that the strategy hears `Answered`
- **Adds to, and makes clearer,** for storage:
  - 0090 (point 5), [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (points 1 and 5) and [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md) (point 3): which of two tokens counts, up to the moment when the try goes out (point 1);
  - 0124 (point 5): a try for which it is too late to fetch still goes out with a token that Spruit has dropped (point 1);
  - [0142](0142-a-token-that-was-found-good-once.md) (point 1): the look as the try goes out is a look for a request, too (point 2);
  - 0133 (point 8): that Spruit's look "right before the try goes out" comes after `MaySend` (point 2), and a token that had been refused before (point 3);
  - [0094](0094-names-for-retries-and-the-waits-that-spruit-brings-along.md) (point 2): a token that had been refused before, and is refused again, is "no token" for the strategy (point 3)
- **Issue:** none

A *good* token is one that has not run out by the machine's clock and that storage has not refused. No program can read from storage with Spruit yet.

## Context

**Several requests share the token that Spruit holds, and each goes at its own pace.** Between two steps of one request, another one can bring a newer token, or storage can refuse the one that Spruit holds. Older records say what follows in many such cases. They leave two open, and one is easy to get wrong.

**Which of two tokens counts?** *For example,* the strategy has granted request A a wait. After it, A fetches a token, and gets a good one that has less than five minutes left. Before A goes on, request B brings a newer one. Record 0107, point 5, says that a token which the credential gives is used, but not by whom if a newer one has come. The same question comes up after the retry strategy has said "yes" to a try. `MaySend` is the program's code, and can take long.

**What if storage has just refused the token to another request?** After a "yes", Spruit waits for nothing that the strategy can hold back (0090, point 6). So it can't get a new token first.

**When is the last look at the clock?** By 0133, point 8, a try that went out with a token that had run out, and that storage refuses, gets another chance: "What counts is Spruit's look right before the try goes out." Spruit also looks at its token before it asks `MaySend`. That look comes too early for this rule, since the token can run out while `MaySend` runs.

## Decision

1. **The token that Spruit holds counts for a request, at each look and as the try goes out.** A request keeps no token of its own beside it, also not one that it has waited for.
   - *At a look before `MaySend`,* if Spruit holds a good one, the request goes on with it. If it holds none, or only one that has run out or was refused, the older rules say whether the request fetches.
   - *After the last such look,* Spruit fetches nothing more for this try. As the try goes out, it takes the last token that it has stored, even if that one is marked as refused. This is the only moment at which a token goes out that Spruit knows to be refused. At every look before `MaySend`, a marked token counts as missing (0124, point 5).
2. **As the try goes out, Spruit looks at the clock once more,** to note whether the token has run out. This is the look that 0133, point 8, means. If the token is good at this look, Spruit has found it good for 0142, point 1, too. So if the token ran out while `MaySend` ran, and storage refuses it, 0133, point 8, holds with all that it says: the request may try once more, once in all.
   - In .NET, if the clock fails at that look, that is a mistake of Spruit's own, and no try goes out (0137, point 2).
3. **In the same look, Spruit notes whether it has already marked that token as refused.** If it has, and this try ends with a 401 too, 0133, point 8, holds in the same way and with the same exceptions, such as for a part that is only fetched ahead: Spruit records the try as failed with "no token" and prepares to retry with a good token. That is the same one chance, not a second one.
   - The log says then that the token had been refused before.

**At the hub, nothing changes.**

## Consequences

- **A read goes on if a new token is all that it needs,** within the limits of 0133, point 8. It doesn't matter how long the strategy took to say "yes".
- **A request can go out in vain** with a token that Spruit knows to be refused. The strategy hears of one more failed try then.
- **In one order of events, the held token is the worse choice:** if storage refuses the newer one, and would still have taken the older one. If Spruit sees that refusal before `MaySend`, it can have to fetch once more. If the try goes out with the newer one, only a mark that is there already gives the request another chance because of that refusal. Otherwise the read can end with "refused".
- **A request that is held up can have to fetch more than once** before its try goes out, if storage refuses each new token to another request first. That is so already for a token that is refused. The request's time limit ends it, if it has one, and so can the strategy, which is asked about each fetch. Without a time limit, Spruit's own strategy never gives up (0094, point 9). Each such additional fetch requires storage to have refused the latest token on another request.
- **The specification follows** in ITEM-24, with the code.

## Alternatives considered

- **For point 1, the held token if it is good, and otherwise the request's own if that is good.** It is right also in that one order. But each request then has to keep a token beside the held one, and there is one more rule on which of the two counts. Before `MaySend`, that rule could hold only until the strategy's first "no" (0133, point 7). And if storage has just refused a newer token of the same credential, it may well refuse the older one too.
- **For point 1, the request's own token as long as it is good.** A request would always go out with the token that it has found good. But the older one runs out sooner, and Spruit would send it although it holds a newer one.
- **For point 3, don't send the try.** No request would go out in vain. But a "yes" of the strategy would be lost, and would no longer mean that the try goes out. A request could also go round several times there, if each new token is refused to another request while `MaySend` runs. And a refusal can still come right after Spruit's look, so a rule for that would be needed as well.
- **For point 3, end the request with "refused".** Nothing new to build. But a request that begins a moment later gets a new token, and goes on.
