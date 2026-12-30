# 0157. A lack of memory while Spruit ends a request to storage

> *In .NET, something has ended a request to storage, such as its time limit, and then memory runs out in what Spruit still has to do for it. The request ends with the lack of memory then, unless an exception of the program's retry strategy had ended it.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree
- **Adds to:** [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (point 15): what it says of a lack of memory in `Ended` holds for every other step that Spruit still takes for the request (point 1)
- **Supersedes in part,** in .NET, on what counts first if memory runs out in such a step:
  - for a request (point 1): [0085](0085-how-long-spruit-waits-for-storage.md) (point 7), [0104](0104-rare-moments-of-a-storage-request.md) (points 4 and 6) and [0137](0137-when-memory-runs-out-or-spruit-makes-a-mistake.md) (point 2);
  - for the shared fetch of a token, after a mistake of Spruit's own (point 2): [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md) (points 4 and 6), [0133](0133-more-rare-moments-of-a-token.md) (points 2 and 3) and [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md) (point 1)
- **Issue:** none

No program can read from storage with Spruit yet.

## Context

**When something ends a request, Spruit still has work to do for it.** If a try is under way, Spruit tells it to stop. If the retry strategy has granted a wait and has not heard how it ended, Spruit calls `Ended`. Memory can run out in each of these steps.

**For `Ended`, the records say what counts then:** the lack of memory (0130, point 15; 0137, point 2). For a request that the program has cancelled, 0130, point 15, says it for all steps. For the others, no record says it. For the shared fetch of a token, a lack of memory goes before a good token even after a mistake of Spruit's own (0133, point 4; 0144, point 1). What remains open is whether memory running out in this last work counts.

*For example,* the limit of a request is over. Spruit tells the try to stop, and there is no memory for that. Does the request end because its time is up, or because memory was lacking?

## Decision

In .NET:

1. **If something has ended a request to storage, and memory runs out in a step that Spruit still takes for that request, the request ends with the lack of memory.** That is so after a mistake of Spruit's own, the end of the limit, a cancellation, a token that didn't come, and a failed try after which no other one is allowed.
   - *If an exception of the strategy had ended the request,* that one stays (0093, point 21).
   - *These steps* are all that come before the end of the request is settled, the last `Ended` that is due included (0137, point 2). What comes later changes nothing.
   - *What the try itself brings after Spruit has given it up* still changes nothing, also a lack of memory (0137, point 1).
   - *What follows for the read and for the strategy* is as after every lack of memory (0130, points 12 and 13): the strategy hears `Abandoned`, if a granted wait has had no `Ended` yet.
2. **It is the same for the shared fetch of a token for storage.** If a mistake of Spruit's own has stopped it, and memory runs out in what Spruit still does for that fetch, the last `Ended` that is due included, each request that still waits gets the lack of memory, also if Spruit holds a good token. A request that a cancellation or its limit has already taken out of the wait no longer hears of it (0130, point 15). What the strategy hears is as in point 1 (0130, point 14).

**In Rust and at the hub, nothing changes.**

## Consequences

- **The program doesn't hear what had ended the request before.** If that was a mistake of Spruit's own, Spruit's telemetry shows it (0137, point 2).
- **The specification follows** in ITEM-24, with the code.

## Alternatives considered

- **For point 1, let what ended the request stay, but for a cancellation and for a lack of memory in `Ended`.** The program would hear why the request ended. But the lack of memory would show nowhere, and the steps beside `Ended` would have another rule.
- **For point 2, let the mistake stay.** A request could go on with a good token. But the lack of memory would show nowhere, and it would count in a single request and not here.
