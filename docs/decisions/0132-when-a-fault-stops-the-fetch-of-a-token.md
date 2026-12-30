# 0132. When a fault stops the fetch of a token

> *Several reads can share one fetch of a sign-in token. This record says what Spruit does if that fetch is lost because the program's retry strategy fails, Spruit makes a mistake, or a Rust runtime ends. Most reads that have a good old token go on. Point 9 says which of these failures Spruit's telemetry has to show, before the first release that can read from storage or from a hub.*

- **Status:** Superseded in part by [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md), [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md) and [0157](0157-a-lack-of-memory-while-spruit-ends-a-request-to-storage.md)
- **Date:** 2026-12-28
- **Deciders:** Peter Shrosbree
- **Adds to, and makes clearer:**
  - [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (point 1), [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (points 2 and 4) and [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (point 14): what holds if the fetch itself is lost;
  - [0104](0104-rare-moments-of-a-storage-request.md) (points 4 and 5) and [0126](0126-rare-moments-of-a-token-for-storage.md) (point 9): when the program gets a failure of `Ended`;
  - 0093 (point 21), [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md) (point 7), 0104 (point 4) and 0126 (point 9): what goes to the log "by its type" is counted too, and point 9 says what the log gives for a panic in Rust;
  - [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (point 4) and 0126 (point 1): a request that joins late has its own second chance;
  - 0126 (point 10): it holds for the hub's token too
- **Supersedes in part:**
  - 0107 (point 4) and 0126 (point 7). If storage's early fetch is lost as in points 3 and 4, the next early fetch waits at least 30 seconds, even if the strategy held the attempt back or heard `Answered`.
  - 0110 (points 14 and 18). If a mistake stops the renewal, it begins again when a read next opens a receiver, also if the strategy held the last attempt back. A pause that has begun still holds.
  - 0110 (point 14), that Spruit reads on while the token is renewed: not if memory runs out in .NET (point 7);
  - 0110 (point 2), that the read ends when its time is up: in .NET, not before the strategy returns (point 8);
  - 0110 (point 9), that Spruit tries again after every other failure: not if a mistake of Spruit's own ends the opening (point 6);
  - 0110 (points 4 and 18), that Spruit has a valid token before an opening: not if the second token has run out too (point 2)
- **Issue:** none

*To fail* means an exception in .NET and a panic in Rust. (A Rust program built to end on every panic ends.) A *good* token is one that has not run out and that Spruit still holds for use under the rules for storage or for the hub. An *opening* is an attempt to open a receiver at the hub. No program can read from storage or from a hub with Spruit yet.

## Context

**Several requests to storage share one fetch of a sign-in token.** What a program reads from a hub shares one too, for a token of its own. A program can bring a retry strategy of its own. Spruit asks it before each try, and tells it with `Ended` how the try went.

**The older records say what follows if a try brings no token.** They leave gaps for a fetch that is itself lost: the strategy fails in one of its methods, a mistake in Spruit's own code stops the fetch, or, in Rust, the runtime in which it runs ends.

*For example,* a program reads four partitions from a hub, and the token is good for 40 more minutes. A mistake in Spruit stops the part that waits for the renewal. All four reads can still go on.

**For each way in which such a fetch can end,** we first worked out what the records say, and then looked at what the code does. In some cases, the records allowed two readings. After a mistake of Spruit's own, .NET gave the exception. Rust said "no token", so the program would have looked for the fault in its own sign-in.

**For a program, two things depend on the answer:** whether a read that still works goes on, and whether anybody learns of the mistake.

## Decision

### What holds for all points

All rules of the older records hold besides, unless the head or a point says otherwise. These matter most here:

- **Who hears of a failure:** each request and each opening that still waits for the fetch. If none does, the program doesn't hear of it.
- **When a cancellation or a limit counts:** once Spruit has acted on a cancellation or a limit to end a request or an opening, it neither takes the result nor starts another fetch (0126, points 3 and 7). In .NET, 0126, point 10, says what counts if the strategy is still running.
- **What that ends:** the request or the opening, and the read, if it needs what that was for. A failure in fetching a part of a file ahead ends no read as long as the part isn't needed (0085, point 5, and 0093, point 13). For an opening in a check that Spruit makes by choice, 0110, point 10, holds. In a group, one partition's error ends the whole read, as every error does.
- **"On time"** means in Rust: if the runtime of the request or the opening has a thread free (0126, point 10).

### The strategy fails in `Ended`

1. **If it is settled that the fetch brings no token, and what each one that waits does next, a failure of `Ended` changes nothing. It only shows as point 9 says.** Otherwise the fetch ends with this failure. Those who wait hear of it as of a failure of `WaitBefore` (0093, points 21 and 22): in .NET, each gets the exception; in Rust, one gets the panic, and the others get "no token". What counts is what is settled before Spruit calls `Ended`. In .NET, neither a good old token nor a limit, a cancellation or a token that didn't come hides a lack of memory (0107, point 8, and 0126, point 9).
   - *Settled:* the old token is good and stays in use; or a limit or a cancellation has ended the waiting; or the token didn't come and no other try is allowed; or another call of the strategy has failed before. So if the strategy holds an early fetch back, a failure of `Ended` doesn't cost the requests their good old token.
   - *Not settled:* another try is allowed after a failed try, or after the strategy has held a try back with no good old token left. Or a token has come. That token isn't used then.
   - So "a token that didn't come" in 0126, point 9, and "no new one has come" in 0104, point 4, mean *for good*.

### A request joins late

2. **A request that joins late has a second chance of its own.** If it joins only at the second fetch of 0124, point 4, that is its first. If that token has run out too, Spruit fetches once more for this request. This holds for storage's token and for the hub's. It has nothing to do with the new fetch of point 3.

### In Rust, the runtime of the fetch ends

3. **If the runtime that fetches storage's token ends, the requests that wait in other runtimes go on.** What the strategy hears is as in point 4.
   - *If the old token is good,* they use it, and the next early fetch begins 30 seconds later at the earliest.
   - *If not,* each of them fetches anew, once each time that it waits for a token: it joins a new fetch, or begins one in its own runtime. For the strategy, that is a new request. If the runtime of that fetch ends too, the request gets "no token".
   - What holds for the hub's token stays open until Rust signs in to a hub.

### A mistake of Spruit's own stops the fetch

4. **The requests and the openings that wait use the old token, if it is good.** At the hub, the mistake itself doesn't touch the receivers that are open. If a wait was granted and has had no `Ended` yet, the strategy hears `Abandoned`, or the outcome of the try if that was known already. The next early fetch begins 30 seconds later at the earliest, except as point 5 says.
5. **At the hub, the mistake can also be outside the fetch: in what Spruit notes about its tokens, or where it decides when to renew.** The mistake itself leaves open receivers alone. Point 4 holds for the fetch if the mistake stops that fetch. Spruit may have changed only some of its notes.
   - *Spruit throws the notes away,* except a pause that has begun, and what it has noted on a fetch or on a call to the hub that is still under way, with the openings that wait for it. It writes the others anew from what it knows for certain: the old token, which connection has taken which token, and which receivers are open.
   - *If Spruit makes the mistake while it notes the result of a sign-in for an opening, that result counts as usual, also if the hub has refused the token.* It is certain by then. This goes before point 6. The program gets no error for the mistake itself. If Spruit makes a mistake again in the next step of this opening, the opening ends as in point 6.
   - *If the mistake has stopped the renewal, it begins again when a read of this hub next opens a receiver.* It doesn't begin by itself after 30 seconds, since that needs Spruit's own clock, which can be what has failed. If the last item here names a pause, the next early fetch waits for its end all the same.
   - *If the mistake stops the renewal while its fetch is under way,* the fetch is given up, unless an opening waits for it. If it brings no token, the next early fetch begins 30 seconds after its end at the earliest, also if a receiver is opened before that. An opening that needs a token doesn't wait for this time.
6. **If the mistake stops the fetch and there is no good token, those who wait for that fetch hear that Spruit is at fault.** So does an opening if the mistake was made in one of its own steps, such as handing over its token, also if that token is good. The renewal goes on then. In .NET, each of them gets the exception. In Rust, each gets an error of a new kind, which has no public name yet. The same error comes in Rust if a mistake of Spruit's own stops a request in its own task, such as one for a part of a file.

A lack of memory is no such mistake (0107, point 8). Nor is a failure of the program's own credential: that is a failed attempt, as before.

### The strategy, while the hub's token is renewed

7. **If the strategy fails while the hub's token is renewed in the background, the failure itself doesn't touch the receivers that are open.** An opening that waits for this token hears of it. If `Ended` has failed, point 1 says whether it does. The next attempt begins 30 seconds later.
   - *A lack of memory in .NET is the exception.* It ends every read with an open receiver of this hub, although none of them waits for the fetch. An opening hears of it only if memory runs out in what it waits for: the fetch of the token, including the strategy's part in it, or the hand-over to the hub.
   - *For storage,* 0107, point 7, stays as it is: there, each fetch begins for a request that waits for it.
8. **If the strategy doesn't return, an opening that waits for the token is treated as a request to storage is** (0126, point 10). In .NET it waits until the strategy returns. In Rust it ends on time.

### The log

9. **Two kinds of failure show in Spruit's telemetry** ([0030](0030-telemetry-interfaces-and-names.md)): **each failure of a strategy that the program doesn't get, and a mistake of Spruit's own as in points 4 to 6, if it stops the renewal of a token or if the program gets no error for the mistake itself.** That has to work before the first release that can read from storage or from a hub.
   - *A log entry* says what has happened. In .NET, it gives the type of the exception. In Rust, it says what has failed, such as the strategy's method. It never gives the text of the exception or the panic, which can hold a secret.
   - *A count* in Spruit's metrics goes up, so that an operator can set an alarm on it. That is so too where an older record says that a failure goes only to the log.
   - The names of the entries and the counts come with the other names of the telemetry.

## Consequences

- **At storage, a failure of the strategy can end a read that has a good token,** as before: if `WaitBefore` or `MaySend` fails, or if `Ended` fails for a token that has come.
- **In .NET, a strategy that never returns holds up an opening that waits for the token for good,** also after a cancellation (point 8).
- **In Rust, if the runtime that fetches storage's token ends during a call of the strategy,** requests in other runtimes learn of the loss only when that call returns (point 3). A request whose limit comes first ends on time.
- **If new requests keep joining and each new token has run out, one fetch can follow the other** (point 2). But tokens that have run out cannot by themselves keep one try waiting without end. If the last token fetched has run out too and Spruit holds no good one, the try goes out with it (0124, point 4).
- **After a mistake that has stopped the renewal (point 5), the hub's token can run out,** if no read opens a receiver before that. The hub can then end the receivers. What follows is as in 0110, point 14.
- **The specification follows** with the code, in ITEM-24 for storage and in ITEM-25 for the hub. The roadmap names the condition of point 9.

## Alternatives considered

- **For point 1, always give the program the failure.** But reads would end that have a good token.
- **For point 1, never give it.** But Spruit then relies again on the strategy that has just failed.
- **For point 2, send the token that has run out.** It can save a call of the credential. But the request has had no second chance.
- **For point 3, count it as a failed try.** But the sign-in service hasn't failed, and a first read could then end with "no token".
- **For point 3, fetch anew only once for a request with all its tries.** But once a request has used that chance, a loss in a later try with no good token left would end it.
- **For point 4, end the reads at once.** But the program can't mend the mistake, and the reads have a good token.
- **For point 5, end the opening whose result Spruit was noting.** But the result is certain, and the opening can work.
- **For point 6, say "no token".** But the program would look for the fault in its own sign-in.
- **For point 7, end all reads of the hub.** But the hub can still let the open receivers read on, even after the token has run out.
- **For point 8, let the opening end on time in .NET too.** But the program might then not hear of an exception that comes later.
- **For point 9, a log entry alone.** It is less to build. But an operator who wants to know how often it happens has to work that out from the log.
