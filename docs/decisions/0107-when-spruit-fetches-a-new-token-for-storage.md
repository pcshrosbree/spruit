# 0107. When Spruit fetches a new token for storage, and no trace id

> *If the token that Spruit holds for storage has less than five minutes left, Spruit tries once to get a new one before the next try, for at most 30 seconds. If that brings none, it goes on with the old one, as long as that is valid. And Spruit sends no trace id of the program to storage.*

- **Status:** Superseded in part by [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md), [0126](0126-rare-moments-of-a-token-for-storage.md), [0129](0129-exceptions-for-rare-moments-of-a-shared-token.md), [0130](0130-more-exact-rules-for-reading-files-from-storage.md), [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md), [0133](0133-more-rare-moments-of-a-token.md), [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md), [0152](0152-when-the-old-token-runs-out-around-an-early-fetch.md) and [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (points 5 and 6), [0091](0091-what-spruit-does-for-traces.md) (points 10 and 12) and [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (points 1 and 2)
- **Supersedes in part,** while the old token is valid: [0085](0085-how-long-spruit-waits-for-storage.md) (point 9, that a token which doesn't come is tried for again), 0090 (points 3, 4 and 12, the pause and the new question after a "no", and that Spruit keeps to the strategy's waits), 0093 (points 1, 3 and 20, how long requests wait for a shared token, that fetching one has no time of its own, and that all of them fail if the strategy refuses) and [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md) (point 8, the 100 milliseconds)
- **Issue:** none

Spruit reads nothing from storage yet. Both rules hold for .NET and Rust, and for storage alone. The tokens for the hub have rules of their own.

## Context

**A token is good for a limited time:** by default [between 60 and 90 minutes](https://learn.microsoft.com/entra/identity-platform/access-tokens#token-lifetime), and [ten minutes at the least](https://learn.microsoft.com/entra/identity-platform/configurable-token-lifetimes#access-id-and-saml2-token-lifetime-policy-properties). No record says how much of that must be left for the next request. If Spruit sends one that has just run out, storage refuses it. If Spruit always waits for a new one, a short outage of the sign-in service stops a read that still has a valid token.

*For example,* the token has three minutes left, and a read needs the next part of a file. The sign-in service answers with an error. Spruit fetches the part with the old token. For the next 30 seconds, all requests use that one. After that, the next request tries again to get a new one, if the old one is still valid.

**Microsoft's library for .NET adds the program's trace id to each request,** if the program has a current span, also with the library's own traces switched off. We ran that. But a read can go on for days, and that span can have ended long ago.

## Decision

### The token

1. **Before each try, and before it asks the retry strategy about that try, Spruit looks at the token that it holds.** If less than five minutes are left by the machine's clock, it fetches a new one. As before, all requests of the hub that need one share that fetch, and for the strategy it is a request of its own.
2. **While the old token is valid, one attempt has to do.** If it brings no new token, the requests that waited go on with the old one.
3. **If the strategy holds that attempt back, the old token is used at once.** That is so if it refuses, asks for a wait of more than zero, or says "no" in `MaySend`. A wait that it had granted, also one of zero, ends as `Abandoned`. No attempt goes out against its word.
4. **An attempt gets at most 30 seconds,** and after the end of one that brought nothing, the next begins 30 seconds later at the earliest. Until then, requests use the old token without asking.
   - There is one attempt and one pause for the whole hub. A request that joins an attempt doesn't make it longer.
   - A request that has 30 seconds or less left of its limit doesn't begin or join an attempt. It uses the old token. This is looked at once, and not again while it waits. So a request can have little time left for storage after an attempt.
   - If the program cancels, only that request stops waiting. If nobody waits any more, the attempt ends, and no pause begins. None begins after point 3 either, since nothing went out.
   - For the strategy, an attempt that is cut off after 30 seconds has failed.
   - Spruit asks the credential to stop, and drops a token that comes later. In Rust, a credential that blocks its thread can't be cut off, and the 30 seconds don't hold for it.
   - **If the old token runs out during an attempt or a pause, all is as before from that moment on.** An attempt that is under way goes on, and is not cut off after 30 seconds. If it fails, the rules for retries hold, and it counts as the first failed try. Each request keeps its own limit and its own cancellation. Those that still wait when the fetch fails for good get "no token".
5. **A token that the credential gives is used, also if it has less than five minutes left.** It can be the same one as before. Spruit then asks for another one 30 seconds later at the earliest, as after an attempt that brought nothing.
6. **After the wait that the strategy has granted, only a token that has run out counts,** as in decision 0090, point 5. Spruit does not look for the five minutes again there.
7. **An exception of `WaitBefore` or `MaySend` stays an exception,** also while the old token is valid (0093, points 21 and 22; [0104](0104-rare-moments-of-a-storage-request.md)). It shows a mistake in the program's code. What an exception of `Ended` does to a token that several requests share stays open, as in 0104.

8. **A lack of memory is no failed attempt.** It ends the read, as everywhere ([0043](0043-the-public-error-for-a-refused-capture-file.md), [0074](0074-the-plain-read-of-a-file-in-memory.md)), also while the old token is valid.

A token that storage demands in the middle of a try belongs to that try alone, as before.

### The trace id

9. **Spruit sends storage no id and no state of the program's trace.** Those are the headers `traceparent`, `tracestate` and `Request-Id`. In .NET, Spruit takes them off, since the library adds them. In Rust, the library adds none as long as nobody gives it a tracer provider, and Spruit gives it none.
10. **Two values still go to storage if the program has set them** for all of Azure's libraries: its application id, and an id for the request (`x-ms-client-request-id`).

**How this fits decision 0091:** the span of a request to storage begins a trace of its own, unless it belongs to an opening or a check of Spruit's. It never hangs under a span of the program's. Point 9 is the same rule for what goes over the network. When Spruit has its own span for a request, it can be decided again whether that one's id is sent.

## Consequences

- **A read goes on through a short outage of the sign-in service,** as long as the old token is valid. If the service is silent, the read can stand still for up to 30 seconds in every minute.
- **If a person has to sign in again just then,** the attempt can end before they are done, and begin anew.
- **A strategy that asks for a wait before every first attempt never gets an early renewal.** The token is then renewed once it has run out.
- **A wrong clock can cost more than time.** The five minutes make up for a clock that is a little slow. If it is slower than that, Spruit can take a token for valid that storage refuses. If it is far too fast, Spruit takes good tokens for old ones, and asks for new ones again and again.
- **A tool that joins traces by these headers cannot tie storage's side of a request to the program's trace.** Microsoft's [list of the columns](https://learn.microsoft.com/azure/azure-monitor/reference/tables/storagebloblogs) in storage's log has none for a trace id, and one for the client's request id. We have not looked at a real log.

**Not settled here:**

- **Whether the id of Spruit's own span is sent,** once there is one.
- **A token that has already run out when it comes,** by the machine's clock.

## Alternatives considered

**For the token:**

- **Five minutes, without the old one as a fallback.** It is one plain rule. But a request can then fail for want of a token while a valid one is there.
- **Only when the old one has run out.** It needs no number, and the fewest fetches. But with a slow clock, storage gets a token that is no longer valid, and in an outage there is nothing to fall back on.
- **In the background,** as Azure's library for .NET does it. No request would wait. But it is work that belongs to no request, and the retry strategy would need new rules for it. It can be added later.
- **Try for a new token as often as the strategy says.** The tries can use up the request's own time, and the old token never has its turn.
- **An attempt without a limit of its own.** If the sign-in service is silent, a request would wait its whole limit and then fail, though it had a good token when it began.

**For the trace id:**

- **None now, and later the id of Spruit's own span.** Storage or a gateway could be tied to the exact request. But we have not seen a use for it.
- **Leave the library's headers.** It takes no code. But they can name a span that ended days ago, and `tracestate` can hold text that the program put there.

## References

- [ITEM-24](../../spec/stream-items.md#requests-to-storage): the rules in full.
