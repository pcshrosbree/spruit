# 0126. Rare moments of a token for storage, and of a strategy that hears of it

> *Several requests can share one fetch of a token for storage, and the program's retry strategy hears of it. This record says what happens if a token runs out just as it comes, if storage refuses the old one meanwhile, if two time limits end at once, or if the strategy fails or takes too long. Most of it is in the specification already. In a few of these moments, .NET and Rust differ on purpose.*

- **Status:** Superseded in part by [0129](0129-exceptions-for-rare-moments-of-a-shared-token.md), [0130](0130-more-exact-rules-for-reading-files-from-storage.md), [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md), [0133](0133-more-rare-moments-of-a-token.md), [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md), [0152](0152-when-the-old-token-runs-out-around-an-early-fetch.md) and [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md)
- **Date:** 2026-12-28
- **Deciders:** Peter Shrosbree
- **Adds to:** [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (points 8, 9, 21 and 22), [0104](0104-rare-moments-of-a-storage-request.md) (what it leaves open about `Ended` and a shared token), [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (points 4, 5 and 7) and [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (points 4 and 5)
- **Supersedes in part:** 0107, point 4, where it says that in Rust the 30 seconds don't hold for a credential that blocks its thread; and 0104, point 2, in Rust, for a token that several requests share
- **Issue:** none

No program can read files from storage with Spruit yet, so "Spruit does" means the design.

## Context

**Spruit fetches a new token early:** when the old one has less than five minutes left. Such an attempt gets 30 seconds, from the call of the credential on. After one that brought nothing comes a pause of 30 seconds (0107). All requests of a hub share a fetch. For the program's retry strategy, a fetch is one request, and the strategy hears through `Ended` how each try went.

**Building this in both languages showed moments that the records don't name.** They are rare. But each one decides whether a read goes on, which error a program sees, or whether the credential is asked again.

## Decision

### A token that runs out as it comes

1. **If Spruit holds no valid token,** "when it comes" in 0124, point 4, is the moment when a request that waits for the token first looks at it. It isn't the one when the credential gives it. A token that runs out in between is fetched once more, and only once.
2. **If Spruit still holds a valid token,** the moment is the one when Spruit stores the new one, right after the strategy's `Ended`. If the new token has run out by then, the old one stays.
3. **A request that is over starts no second fetch,** whether a cancellation or its limit has ended it. Nobody asks the strategy for it, and nobody calls the credential for it. Other requests that still wait can.

### A token that storage refuses

4. **If storage refuses the old token during an early attempt, that attempt goes on.** It is no longer cut off after 30 seconds, and ends with the limit of each request that waits. The same holds for an old token that runs out (0107, point 4).
5. **If a try has ended with a 401, Spruit drops the token also if the request ends for another reason at that moment:** a cancellation, the end of its limit, or a fault in the program's strategy. The program hears of that other reason. If the try is given up before Spruit has seen the 401, the token stays. As in 0124, point 5, Spruit drops only the token with which the request went out first.

### The 30 seconds of an early attempt

6. **In Rust too, requests go on with the old token after 30 seconds if the credential blocks its thread,** as long as the program's runtime has another thread free. Otherwise they go on once the credential lets its thread go. A later attempt can call such a credential again while it still blocks.
7. **Spruit can look at the time late,** for example when the machine is busy. By then, more than one thing can have happened. The first line that fits counts:

   | What Spruit finds | What the strategy hears | Pause after it |
   | --- | --- | --- |
   | The credential gave a token within the 30 seconds | `Answered` | only if the token has less than five minutes left, or has run out |
   | The credential said within the 30 seconds that there is no token | `Failed` | yes |
   | The 30 seconds were over while a request still had time left, and that request hasn't been cancelled by the time Spruit looks. A token that came later is dropped | `Failed` | yes |
   | Anything else: everybody has been cancelled by the time Spruit looks, also after the 30 seconds, or the last limit was over before the 30 seconds or at the same moment | `Abandoned` | no |

   Once Spruit has acted on a cancellation, a limit or the end of the 30 seconds, what it finds later changes nothing (0093, point 8). In Rust, it acts on a cancellation at once, when the program drops the request. A request that is cancelled, or whose limit is over, ends by that at its next step at the latest, also if a token has come. Whether Spruit uses the token is for points 2, 9 and 11.
8. **The pause after a token with less than five minutes left** counts from the moment when the credential gave it, and not from the end of `Ended`.

### A strategy that fails or takes too long

9. **If `Ended` fails for a token that several requests share,** the first cause counts, if there is one: a limit, a cancellation, or a token that didn't come. Then the failure only goes to the log, by its type (0104, point 4). Without such a cause, it is as for `WaitBefore` and `MaySend` (0093, points 21 and 22). In .NET, each request that waits gets the same exception. In Rust, one of their streams passes the panic on, and the others fail with "no token". The token of that fetch isn't used, and the next request that needs one fetches it. In .NET, a lack of memory is never hidden behind a first cause (0107, point 8).
10. **If a strategy is still running when the limits end, and the question is about a shared token, the languages differ:**
    - *In .NET,* the requests wait until the strategy returns. If it fails, all of them hear that. If it refuses, each one hears that which hasn't been cancelled meanwhile. It is the same as for a single request.
    - *In Rust,* each request ends on time, with "time is up", if the program's runtime has another thread free. If nobody waits any more when the strategy fails or refuses, nobody hears of it.
11. **If everybody leaves while `Ended` runs for a token that has just come,** .NET keeps that token, and Rust drops it. So in Rust, one more fetch can follow.
12. **If one request leaves during a wait that the strategy has granted for a shared token, the wait goes on for the others.**

## Consequences

- **A new token can end sooner than the old one, and still takes its place,** if it is valid when it is stored (0107, point 5). If it then runs out before a request looks at it, point 1 holds, and Spruit fetches once more.
- **A faulty strategy shows another error in Rust than in .NET** (point 10). In Rust, its failure can go unnoticed.
- **If everybody is cancelled just after the credential has said "no token", the strategy can hear `Abandoned` in Rust and `Failed` in .NET.** Only after `Failed` is there a pause (point 7).
- **A new token can come with more than five minutes left, and still have run out when Spruit stores it.** That takes an `Ended` of more than five minutes, or a jump of the machine's clock. The old token stays, if it is valid (point 2). Rust then begins a pause at that moment. .NET counts it from when the new token came. So .NET can call the credential again sooner, after a slow `Ended` at once.
- **A strategy that hangs holds up every request in .NET that waits for the token,** past its limit and past a cancellation. In Rust it doesn't, if a thread is free.
- **A credential that blocks its thread each time and never lets go takes one more thread with each attempt in Rust:** about one a minute, so up to five while the old token is valid. It can be more if the requests that wait are cancelled before the 30 seconds are over, since no pause follows then. If no thread is left, the program's runtime stands still.
- **The specification follows** (ITEM-24). Points 2, 3 and 7 come with this record. The others are there already, or come with the code.

## Alternatives considered

- **For point 1, use the moment when the credential gives the token.** It is closer to the words of 0124. But if each token runs out before a request looks at it, Spruit could fetch again and again without a wait. It would need a limit for that.
- **For point 2, use the first look too.** It would be one moment for both cases, and the old token would stay a little longer. But Spruit would have to keep two tokens until then.
- **For point 7, always let the limit count if it is over at that look.** Spruit would compare no times, as for an answer of storage (0093, point 8). But an attempt that had failed would have no pause, and the next request would ask a silent sign-in service at once.
- **For point 8, count from the end of `Ended`.** There would always be 30 seconds between the moment when requests can use the token and the next attempt. But a slow strategy would put that attempt off, while the token has little time left.
- **In Rust, wait for a credential that blocks.** Record 0107 would stay as it is. But a read would stand still although a good token is there.
- **In Rust, make no new call while an earlier one still blocks.** Such a credential would take one thread and no more. But if it hangs for good, the hub gets no token any more.
- **Let Rust wait for a slow strategy, or let .NET end on time.** The languages would agree. But in Rust, a strategy that hangs would then hold every request up. In .NET, an error of the program's could get lost behind "time is up".
- **For point 11, let both languages keep the token, or both drop it.** Either is a change in one of them, for one fetch that is saved or not.
