# 0129. Exceptions for rare moments of a shared token

> *When requests share the fetch of a sign-in token, a thread can stand still in the middle of a step. The program's retry strategy can then get another result than record 0126 says, or Spruit can drop a token that came just in time. No wrong token goes out because of that, and no request's limit gets longer.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0126](0126-rare-moments-of-a-token-for-storage.md), point 7 (its table; and for Rust, that Spruit acts on a cancellation at once), and for Rust also point 10 (that each request whose limit is over hears "time is up"); [0107](0107-when-spruit-fetches-a-new-token-for-storage.md), point 4 (when a pause follows) and point 5 (that a token which the credential gives is used); and [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md), point 14 (when an attempt has brought nothing)
- **Issue:** none

No program can read files from storage or events from a hub with Spruit yet, so "Spruit does" means the design.

## Context

Record 0126 says which result counts if a token comes, a request's limit ends or the program cancels at nearly the same time. But requests can run on several threads. Between finding something and acting on it, a thread can stand still, for example on a busy machine.

*For example,* Spruit asks for a new token while the old one is still good, and gives that attempt 30 seconds. The credential gives a token after 29.9 seconds, but its thread stands still before it hands the token over. By record 0126, the strategy should hear `Answered`. It hears `Failed`. Spruit drops the new token, goes on with the old one, and waits 30 seconds before it asks again.

Reviews of the code kept finding such moments. The known ones that we could mend are mended. In others, no order of the steps keeps a thread from standing still between two of them.

## Decision

1. **If a thread stands still in the middle of a step, or a task runs a moment later than it could, and something else happens to the same token meanwhile, these exceptions are allowed:**
   - The strategy gets another of the three results `Answered`, `Failed` and `Abandoned` than record 0126 says, or ITEM-25 for the hub's token.
   - A pause of up to 30 seconds is added or left out. The credential is called once more or once less.
   - Spruit drops a token that came just in time.
   - At the sign-in to the hub, an attempt counts as one that brought nothing although the hub has just said yes. Usually Spruit still takes the token a moment later. Otherwise it asks for another one after the pause.
   - In Rust, a request whose limit is over can get the strategy's panic or "no token", and not "time is up": if it hears of the panic only after its limit, or if nobody has any time left when the fetch ends. If it gets the panic, another one that still has time gets "no token".
2. **Three things don't happen because of such a moment:** no wrong token goes out, no request's limit gets longer, and no memory stays behind. *A wrong token* is one that has been refused or has run out, and that Spruit's rules hold back.
3. **Anything beyond point 1 is a fault,** and is mended.

## Consequences

- **A strategy that counts results can count one wrongly each time.**
- **A request can end with "time is up" although its token came just before.** That is no exception: record 0126, point 7, and record 0093, point 8, have it so. The next request uses the token that Spruit holds then, or fetches another.
- **In Rust, point 2 rests in part on a test that takes the steps in random order. In .NET, and at the hub, it rests on reading the code.** No test can stop a thread at every place.

## Alternatives considered

- **Mend each such moment as it is found.** Record 0126 would stay nearer to the letter. But nobody can say when the last one has been found, and for some there is no mend.
