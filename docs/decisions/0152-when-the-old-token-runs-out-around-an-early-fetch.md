# 0152. When the old token runs out around an early fetch

> *Spruit fetches a new sign-in token for storage while the old one is still good, and the old one can run out just then. At each step of the fetch, Spruit now looks whether the token that it holds has run out, and goes by that: when a request goes on, when the program's retry strategy has answered, when an attempt has failed, and when its 30 seconds are over.*

- **Status:** Superseded in part by [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md)
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part,** for storage:
  - if a token has come that Spruit didn't store, and the held one has run out by the time a request goes on (point 1): [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (point 4), that such an attempt counts as one that brought nothing, for which fetch is the second one; and [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md) (point 1), that the request looks for a token anew, like every other;
  - if the old token has run out or was refused by the time Spruit notices the end of the 30 seconds (point 3): [0126](0126-rare-moments-of-a-token-for-storage.md) (point 7, the third line of its table), that the attempt has failed, and that a token which came after the 30 seconds is dropped; and [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (point 4), that an attempt gets at most 30 seconds
- **Makes more exact,** for storage:
  - 0126 (points 1 and 2), [0133](0133-more-rare-moments-of-a-token.md) (point 9) and [0142](0142-a-token-that-was-found-good-once.md) (point 3): how a token that Spruit didn't store counts for a request's second fetch (point 1);
  - 0133 (point 7): that a request has its second fetch after a "no" too, whatever began the fetch that it waited for, and which fetch that is (point 1);
  - 0144 (point 3): that a fetch which follows a refusal isn't the second one after a "no" either (point 1);
  - 0126 (point 4): that a refusal of the old token also counts after the 30 seconds, as long as the attempt hasn't been cut off (point 3);
  - 0107 (points 3 and 4), 0133 (point 4) and 0144 (points 1 and 2): when Spruit looks whether the old token has run out during an early fetch (points 2 and 3)
- **Issue:** none

A *good* token is one that has not run out by the machine's clock and that Spruit still holds for use. An *early fetch* is one that Spruit begins while the old token is still good. No program can read from storage with Spruit yet.

## Context

**An early fetch and an ordinary one follow different rules.** An early one has one attempt of at most 30 seconds, and isn't made if the retry strategy asks for a wait above zero, gives up or says "no" (0107, points 2 to 4). Once Spruit has seen that the old token has run out, the fetch is an ordinary one: it isn't cut off, and it waits and tries again as the strategy says (0144, point 2).

**The records don't say at which steps Spruit looks.** *For example,* the old token has five seconds left. Spruit asks the strategy about an early fetch, and `WaitBefore` takes ten seconds to answer: wait for two seconds. The old token has run out by then. Is the fetch not made, or does it wait?

**For the end of the 30 seconds, two records can be read against each other.** *For example,* the old token is good for 31 seconds after the attempt began. The machine is busy, and Spruit notices only after 32 that the 30 seconds are over. By 0126, point 7, an answer of the credential within the 30 seconds counts first. Otherwise, the strategy hears `Failed` if a request had time left at 30 seconds and is still uncancelled when Spruit looks, or `Abandoned` if there is none. By 0144, point 2, the fetch is an ordinary one once a look has found the token run out, and a look at 32 would.

**A token that has run out when it comes is fetched once more** (0124, point 4). *For example,* the credential gives such a token while the old one has five seconds left, and Spruit keeps the old one. The machine is busy, and the request goes on only after six seconds. By then, the old token has run out too, and Spruit has to fetch. By the words of 0124 and 0144, the attempt brought nothing, and the request begins anew, with its second fetch still to come.

## Decision

For storage:

1. **If a token has come for a request, and the one that Spruit holds has run out as the request goes on, the next fetch of this request is its second one, if it still has that.** It makes no difference whether Spruit had stored the token that came, or whether another request has brought the held one meanwhile. If the token that Spruit holds after that fetch has run out too, then before a "no" of the strategy, the request goes out with it (0144, point 3). After a "no", the fourth item here counts.
   - While Spruit holds a good token, it keeps that one if the new one ends no later (0133, point 9). The new one counts here all the same, also if it had run out when it came.
   - A token that Spruit accepts as the result of the fetch counts, even if it keeps the old one. A token that is dropped at the cut-off (0126, point 7) counts as no token.
   - That is so before a "no" of the strategy and after one, and it makes no difference whether the fetch was an early one. The second chance comes once for each time that a request waits for a token before a try (0133, point 7).
   - After a "no", what 0133, point 7, and 0142 say of the held token stays as it is. If another request has brought it, and Spruit has never found it good, that is no reason for a fetch. If it was good and has run out since, it is one, also if the request has had its second fetch.
   - This record doesn't say whether the fetch of the look after a wait that the strategy has granted uses up this second one. It doesn't say either whether another request's look counts at a request's first look, after a "no", at the token of its second fetch (0142).
   - If no token came, 0144, point 1, holds as before.
   - If storage has refused the token that came before the request looked, the fetch that follows isn't the second one (0144, point 3). That is so after a "no" too. Whether Spruit fetches then, the held token decides (0133, point 7).
2. **When the strategy has answered in `WaitBefore` or `MaySend` about an early fetch, Spruit looks whether the old token has run out, before it acts on the answer.** If it has, the fetch is an ordinary one, and the answer holds as for every ordinary one. It also looks when an early attempt has failed: if the token has run out, that is the first failed try (0107, point 4).
3. **When Spruit notices that the 30 seconds of an early attempt are over, it looks whether the old token has run out or storage has refused it, before it cuts the attempt off.** If so, the attempt goes on as an ordinary one, whether that happened before the end of the 30 seconds or after it. If not, the attempt is cut off.
   - What came within the 30 seconds counts first: a token, or the credential's word that there is none (0126, point 7). If the attempt goes on, a token that came after them counts too.
   - The look of any request counts too, also one between the end of the 30 seconds and this look. Once one has found the token run out, the fetch stays an ordinary one, also if the clock is then set back (0144, point 2).
   - If nobody waits for the attempt any more, it is over, and 0126, point 7, and 0133, point 5, say as before what the strategy hears and whether a pause follows. The same holds where the attempt is still cut off.

**At the hub, nothing changes.**

## Consequences

- **Each time that a request waits for a token before a try, it has one second fetch,** and before a "no", if that brings a token that has run out too, storage decides. After a wait that the strategy has granted, it has another one, unless the strategy has said "no" to the try (0133, point 7).
- **After a "no", a request can fetch more often than that.** Point 1 and 0133, point 7, say when.
- **If the strategy gives up while the old token runs out, a request can end with "no token".** It does so if Spruit holds no good token as the request goes on (0144, point 1).
- **What the strategy hears can depend on how late Spruit looks.** If the token ran out or was refused just after the 30 seconds, a look on time cuts the attempt off, and a late one lets it go on.
- **An attempt can go on for longer than 30 seconds although the old token was good for all of them.** Each request still ends with its own limit.
- **The specification follows** in ITEM-24, with the code.

## Alternatives considered

- **For point 1, let the request begin anew, as the older records have it.** The credential would get one more chance to give a good token, and a request that goes out in vain could be saved. But that costs one more call, and it would matter whether Spruit had stored a token that nobody can use.
- **For point 1, give no second chance after a "no" if the request held a good token as it began to wait.** That saves one call of the credential. But the request could go out in vain, and it would matter what it had held.
- **For point 2, don't look there.** The fetch would stay an early one unless another look had found the token run out. But Spruit would drop the strategy's answer and ask it again for the same need.
- **For point 3, go by which came first, the end of the 30 seconds or that of the token.** What the strategy hears wouldn't depend on how late Spruit looks. But an attempt would be cut off that may be about to bring the token, with no good one to go on with. Spruit would have to work out from a clock that can be set when the token ran out. And for a refusal, it would have to note the time, or follow another rule.
