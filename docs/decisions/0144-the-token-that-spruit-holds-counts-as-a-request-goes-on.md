# 0144. The token that Spruit holds counts as a request goes on

> *Several requests to storage can wait for one fetch of a sign-in token, and go on one by one after it. What counts then is the token that Spruit holds as a request goes on: a good one is used, also if it came only after the fetch had failed, and of two that have run out, the held one goes out. And if the old token runs out during an early fetch, that counts only if Spruit has seen it.*

- **Status:** Superseded in part by [0152](0152-when-the-old-token-runs-out-around-an-early-fetch.md), [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md) and [0157](0157-a-lack-of-memory-while-spruit-ends-a-request-to-storage.md)
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part,** for storage:
  - [0133](0133-more-rare-moments-of-a-token.md): that those who wait get "no token" only if Spruit holds no good one "at the end of the fetch" (its words on 0107, point 4, and on 0124, point 4, and in the same way its point 7). The moment when the request goes on counts now (point 1);
  - [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (points 2 and 3) and 0133 (point 1): that after an early fetch without a new token, the requests that waited use the old one, in .NET "as soon as `Ended` has returned". In Rust, [0126](0126-rare-moments-of-a-token-for-storage.md) (point 6) says the same for the end of the 30 seconds. They use the good token that Spruit holds as each of them goes on (point 1);
  - [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md) (points 3 and 4): that those who wait use the old token, if it is good. They use any good one that Spruit holds then (point 1);
  - [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (points 1 and 20): that a request ends at once if a wait for the shared token is too long for it, and that it gets "no token" if the strategy refuses the fetch or gives up on it. That is so only if Spruit holds no good token by then (point 1);
  - 0107 (point 4), 0126 (point 4) and 0133 (point 4): that an early fetch becomes an ordinary one from the moment when the old token runs out. It does so only once Spruit has seen that (point 2);
  - [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (point 4) and a sentence in the consequences of 0132: that a request whose second fetch has brought a token that had run out goes out with that one, also if Spruit holds a newer one by then (point 3)
- **Adds to, and makes clearer,** for storage:
  - 0133 (points 3 and 4) and 0132 (points 1 and 6): when Spruit holds a good token, or none (point 1);
  - 0124 (points 4 and 5) and 0126 (point 1): which fetch counts as the second one if storage has refused the token that a request had waited for (point 3)
- **Issue:** none

A *good* token is one that has not run out by the machine's clock and that Spruit still holds for use. An *early fetch* is one that Spruit begins while the old token is still good. No program can read from storage with Spruit yet.

## Context

**Requests share the fetch of a token, and go on one by one after it.** Between the end of the fetch and the moment when a request goes on, some time can pass: the machine is busy, or, in .NET, the strategy's `Ended` is still running. In that time another request can begin a new fetch, and that can bring a good token.

*For example,* requests A and B wait for a token, and Spruit holds no good one. The fetch fails for good. B goes on first and ends with "no token". A new request C fetches again, and now the credential gives a good token. Only then does A go on. By record 0133, A ends with "no token" too, since Spruit held no good token at the end of the fetch that A had waited for. Record 0132, point 6, names no moment for a fetch that a mistake of Spruit's own has stopped.

**The second question is about the machine's clock.** An early fetch is cut off after 30 seconds, and has one try. If the old token runs out meanwhile, it becomes an ordinary one, which may take longer and try again (0107, point 4). But the machine's clock can be set back. Then a token that had run out is good again, and perhaps nobody has looked at it in between.

**The third question is which of two tokens goes out if both have run out.** A token that has run out when it comes is fetched once more. If the next one has run out too, the request goes out with it, and storage decides, since the machine's clock can be the one that is wrong (0124, point 4). But by the time the request goes on, another request can have brought a newer token, which has run out too. After a "no" of the retry strategy, a request takes the newer one over (0133, point 7). Before one, by 0124, it goes out with its own.

## Decision

1. **If a shared fetch of a token for storage ends without one, the token counts that Spruit holds as the request goes on,** and not the one that it held as the fetch ended. If that token is good, the request uses it.
   - *That holds for every such end* of a fetch before a try: after a failure for good, if the strategy refuses the fetch or gives up on it, after a mistake of Spruit's own, and in Rust also if the runtime of the fetch has ended.
   - *All that goes before a good token still does* (0133, point 4; 0126, point 10): for example, a request whose limit is over ends with "time is up".
   - *If the strategy asks for a wait that is too long for a request* (0093, point 5), and the fetch is an ordinary one, Spruit looks at the token that it holds just before that request would end, whether the fetch goes on for others or not. If that token is good, the request uses it. If not, the request ends with "time is up". If its limit itself is over by then, it ends with "time is up" also beside a good token. An early fetch is held back by any wait above zero (0107, point 3), so the next item holds for it.
   - *If Spruit holds no good token as the request goes on,* the older rules say what the request hears, or whether it fetches anew. After a mistake, that is 0132, point 6, within 0133, point 3. After the end of the runtime in Rust, it is 0132, point 3. After any other fetch that was still an early one when it ended without a new token, the request looks for a token anew, like every other.
   - *Whether a failure of `Ended` counts* stays settled as before (0132, point 1). The request uses the old token only if it is still good as the request goes on.
   - *After a mistake,* Spruit asks the clock whether a token has run out only if it holds one, since the clock can be what has failed. If the clock fails at that look, the token counts as not good.
2. **Whether the old token has run out during an early fetch goes by what Spruit has seen.** If no look has found it run out, the fetch stays an early one, also if the token had run out for a while by the machine's clock, and the clock has then been set back. So the attempt is cut off after 30 seconds, and no other try follows. Once a look has found the token run out, the fetch is an ordinary one and stays one (0133, point 4). The same goes if storage has refused it, as before (0126, point 4).
3. **If a request has had its second fetch, and what came has run out too, the token counts that Spruit holds as the request takes the end of that fetch.** That can be a newer one that another request has brought.
   - *If it is good,* the request uses it, as before.
   - *If it has run out,* the request goes out with it all the same, whether it was good before or not, and fetches no further one for that.
   - *If Spruit holds none,* the request fetches anew (0124, point 5).
   - *A fetch that follows a refusal isn't that second fetch.* If storage refused the token that a request had waited for before the request looked, and Spruit holds no good one, the request fetches as if none had come (0124, point 5), also if Spruit holds a newer token that has run out. That holds as long as the strategy hasn't said "no" to the try (0133, point 7). If the request has had its second fetch already, a token that has run out is no reason for another one, and the request goes out with it, as above.
   - *After a "no" of the strategy,* 0133, point 7, and [0142](0142-a-token-that-was-found-good-once.md) hold as before.

   This record doesn't say what holds if the held token changes after that, but before the try goes out.

**At the hub, nothing changes.**

## Consequences

- **A read goes on if a good token is there.** But of two requests that waited for the same fetch, one can end with "no token" and the other go on.
- **A program can miss a mistake of Spruit's own** that it would have heard of. Spruit's telemetry shows it then (0132, point 9).
- **A request can go out with an old token that has really run out,** if the machine's clock was right before and is now slow. If storage refuses it, the request can end with "refused". That can happen with every slow clock, whatever Spruit has seen.
- **A request can go out with a token that it hasn't fetched itself,** also with one that has run out (point 3). That is so after a "no" already.
- **The specification follows** in ITEM-24, with the code.

## Alternatives considered

- **For point 1, stay with the moment when the fetch ended,** and say the same for a mistake. All who waited for the same fetch would go by the same token. But a read would end with an error although a good token is there.
- **For point 2, let it count that the old token had run out, whoever has seen it.** That is closer to the words of 0107, point 4, and if the clock was right before, the wait can bring a token that works. But Spruit would have to notice a moment at which nobody looks. A timer could catch some of these cases by looking at about that moment. A clock that nobody can set doesn't help at a later look: it can't tell whether the machine's clock was set back before the token ran out or after. And the requests would wait, for as long as their limits allow, although the old token is good by the only clock that Spruit can ask.
- **For point 3, stay with the request's own token.** A request would always go out with the token that it has waited for. But of two tokens that have run out, storage is likelier to take the newer one, and before a "no", Spruit would go by another token than after it.
