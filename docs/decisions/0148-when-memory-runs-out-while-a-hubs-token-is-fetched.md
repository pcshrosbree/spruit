# 0148. When memory runs out in .NET while a hub's token is fetched

> *In .NET, memory can run out while Spruit fetches a sign-in token for a hub. The program's retry strategy then hears `Abandoned`, as it does for storage, whatever the credential had answered. The record also says how far Spruit looks into an exception for a lack of memory.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part,** in .NET:
  - if memory runs out in the fetch of a hub's token: [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (point 7) and [0133](0133-more-rare-moments-of-a-token.md) (point 9), that the strategy hears `Answered` once the credential has given a token, and 0090 (point 7), that it hears `Failed` once the credential has said that there is none (point 1);
  - if an exception holds a lack of memory that Spruit doesn't find with its bound of 100 (point 2): [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (points 13 and 14) and [0137](0137-when-memory-runs-out-or-spruit-makes-a-mistake.md) (point 2), that an exception which holds a lack of memory inside it counts as one
- **Adds to, and makes more exact,** in .NET:
  - 0130 (points 13 and 14), [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (points 16 and 18) and [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md) (point 7): what the strategy hears if memory runs out in the fetch of a hub's token, or in the middle of an opening (point 1);
  - [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (point 8), [0126](0126-rare-moments-of-a-token-for-storage.md) (point 9), 0130 (point 15), 0132 (points 1 and 7) and 0133 (points 2 to 5): which exception counts as a lack of memory there (point 2)
- **Issue:** none

No program can read from storage or from a hub with Spruit yet, so "Spruit does" means the design.

## Context

A program can bring its own retry strategy. Spruit tells it how each wait ended that it had granted: `Answered`, `Failed` or `Abandoned` (0090, point 7). If memory runs out while Spruit fetches a token for storage, the strategy hears `Abandoned`, whatever had been answered by then (0130, points 13 and 14).

**For a hub's token, no record makes this exception.** 0132, point 7, says only which reads end. *For example,* the credential has given a token for a hub, and memory runs out before Spruit has called the strategy's `Ended`. By 0090, the outcome is known, so the word would be `Answered`.

**An exception of the program can hold others.** Record 0130 says that it counts as a lack of memory if it holds one inside it. .NET's type for that is `AggregateException`. Such exceptions can stand inside each other, as deep as the program likes, and one can stand in many places. So a look at everything could take practically for ever, or use up the stack.

## Decision

In .NET:

1. **If memory runs out in the fetch of a hub's token, and a wait that the strategy granted for that fetch has had no `Ended` yet, the strategy hears `Abandoned`,** also if the credential had answered already, with a token or without one, and also if the credential itself threw the lack of memory. That is so for the renewal in the background and for a fetch that an opening waits for.
   - *What stays:* which reads end, and who hears of it (0132, point 7); what counts if `Ended` throws then (0130, point 13); what the strategy hears if a mistake of Spruit's own stops the fetch (0132, point 4); that what comes after Spruit has given the fetch up changes nothing (0137, point 1); and the exceptions of [0129](0129-exceptions-for-rare-moments-of-a-shared-token.md).
   - *What the strategy hears of the opening itself* stays too (0110, point 16). If the hub asks for a token in the middle of a try, and memory runs out in that fetch, that is `Failed`: the receiver didn't open. The strategy isn't asked about such a fetch (0090, point 6), so point 1 doesn't hold for it.
2. **When Spruit looks into an exception for a lack of memory, it opens at most 100 exceptions of the type `AggregateException`,** the outermost one included if it is of this type, however many others each of them holds, and whether they stand inside each other or side by side. It goes through the others that one holds in their order, and opens each of that type before it goes on to the next. One that stands in several places counts each time. After the 100th, it opens no more, but still looks at the others that stand in those it has opened. What stands only in further ones counts as no lack of memory. Exceptions of other types don't count: wherever such a one stands, Spruit goes on to the one that it holds.
   - *If Spruit finds no lack of memory in this way, the ordinary rules hold* for a failure of the strategy, of the credential, or of the AMQP library. *For example,* if the credential threw the exception, the attempt has failed, and those rules say whether another one follows.

In Rust, an error of the program's credential counts as a failed attempt, also if it reports a lack of memory (0130, point 14). Nothing changes there.

## Consequences

- **A strategy hears the same word for both kinds of token.** It isn't told that the credential had answered.
- **A circuit breaker isn't told that the sign-in has failed.** But it isn't told either that it worked, so it lets the next request through only later.
- **A program whose exceptions hold a lack of memory beyond that bound** doesn't get it as one. After a failed attempt of the credential, Spruit may even try again.
- **Without a time limit, a request can fetch a token again and again,** if storage refuses each new one to another request before this one looks (0124, point 5, and [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md), point 3). No rule of Spruit's ends that. The program can cancel, and a strategy of its own can give up.
- **The specification follows** in ITEM-24 and ITEM-25, with the code.

## Alternatives considered

- **For point 1, the credential's answer if there was one:** `Answered` or `Failed`, and `Abandoned` only without one. A breaker would hear at once that the credential works. But storage's token has another rule, and the word would depend on a moment inside Spruit that no program can see.
- **For point 1, always `Failed`.** But the trouble is in the program's own memory, and a breaker would count it against the sign-in.
- **For point 2, look into each exception once, however many there are.** Nothing would be missed. But Spruit would have to remember which ones it has seen, and that needs memory at a moment when memory can be lacking. If it is, an exception that holds no lack of memory would count as one.
