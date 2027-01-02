# 0137. When memory runs out, or Spruit makes a mistake, beside something else

> *Three rare moments of a read. A try is given up, and only then does its memory run out: that no longer counts. In .NET, a mistake of Spruit's own stops a request to storage: the program hears of it, and Spruit doesn't try again. And in .NET, memory is lacking to tell the hub that a connection or a receiver is closed: Spruit goes on without that.*

- **Status:** Superseded in part by [0148](0148-when-memory-runs-out-while-a-hubs-token-is-fetched.md), [0157](0157-a-lack-of-memory-while-spruit-ends-a-request-to-storage.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to:**
  - [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md) (points 4, 6 and 9): what holds for a request to storage in .NET, beside the fetch of a token, if a mistake of Spruit's own stops it (point 2);
  - [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md): what an opening brings after Spruit has given it up (point 1)
- **Supersedes in part:**
  - [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (point 15), that in .NET a lack of memory goes before a cancellation whenever both have happened before the program hears of either: not if the try had been given up before (point 1);
  - [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (point 8), [0104](0104-rare-moments-of-a-storage-request.md) (points 3 and 7) and [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md) (point 7), in .NET, that an answer which has arrived whole counts, and that an exception of `Ended` after it counts: not if a mistake of Spruit's own comes before the moments that point 2 names;
  - [0138](0138-when-a-shared-connection-to-a-hub-closes.md) (points 1 and 3), in .NET, that Spruit tells the hub when it closes a connection or gives up a receiver: not if memory is lacking for that (point 3)
- **Issue:** none

## Context

**Spruit makes requests to storage in the background,** also ahead of need, and can give one up: because the program cancels, or because its time is up. What such a request still does then, nobody waits for. Record 0130 says what counts first if memory runs out, but by its letter a request that was given up counted too.

**A mistake of Spruit's own,** such as one of its clock, can stop a request in the middle. Record 0132 says what follows for the fetch of a token that several requests share, and for a single request in Rust. For a single request in .NET, nothing was said.

**Record 0138 has Spruit tell the hub** when it closes a connection or gives up a receiver. It says nothing of a lack of memory.

## Decision

1. **What a try brings after Spruit has given it up changes nothing.** When the program cancels or the request's time is up, Spruit looks once whether the try is over. If it isn't, Spruit gives it up and doesn't wait for it. A lack of memory in which the try ends only then doesn't count. What the program hears goes by the older rules, as if there had been none: of a cancellation first, and otherwise that the time is up.
   - *If the try had ended for lack of memory by the time of that look,* 0130, points 12 to 15, hold as before.
   - *The strategy's `Ended`* is no part of the try. If it runs out of memory, 0130, point 15, holds as before.
   - *The same holds for an opening at the hub:* if Spruit has given it up, what comes later changes nothing for it, also a lack of memory. A connection that comes all the same serves the reads that still need it, and is closed if there is none (0138).

   *For example,* the program cancels. Spruit looks whether the try is over. It isn't, so Spruit tells it to stop and leaves it. Then the try runs out of memory. The program hears of the cancellation. It is the same with a whole answer that comes too late (0093, point 8) and with an early fetch of a token (0126, point 7).
2. **If a mistake of Spruit's own stops a request to storage in .NET, the request ends with that exception, and Spruit doesn't try again.** If the read needs the request, the read ends with it too, after the events that are due.
   - *If something else had ended the request before the mistake,* the mistake changes nothing. What the program hears goes by the older records, as if there had been no mistake. That can be a cancellation, the limit, a token that didn't come, a failed try after which no other one is allowed, an exception of the strategy or a lack of memory.
   - *An answer that has arrived whole doesn't count if the mistake comes before Spruit has settled how the request ends.* Spruit settles that right after `Ended`. The request ends with the mistake, and the events of that answer don't come out. Those bytes of earlier tries that count stay (0127, points 5 to 8). Once Spruit settles on using the answer, a later mistake changes nothing. It is so for the fetch of a token too, where a token that had come is lost (0133, point 2).
   - *The strategy:* if a wait was granted and has had no `Ended` yet, it hears what came of the try if that is known already, and otherwise `Abandoned`. In a single request, nothing that could stop the request runs while that call does. So a mistake that stops it comes before the call or after it. If the mistake came first and `Ended` then throws, the mistake stays: what counts is what Spruit has found before that call (0104, point 5). If `Ended` threw first, the older rules say whether that exception counts (0104, points 3 to 5). An exception that holds a lack of memory inside it counts as one (0130, point 13).
   - *But if that `Ended` runs out of memory,* the program hears of the lack of memory. It is so for the fetch of a token too (0133, point 2).
   - *A cancellation goes before the mistake,* as long as the program hasn't heard of the mistake. If there is none, the end of the request's limit goes before the mistake, if it is over too when Spruit settles how the request ends. That is after an `Ended` that was still due. It is so for the fetch of a token too (0133, point 3). If the clock fails at that look, the last look for this request that worked counts. If none has worked, the limit counts as not over.
   - *A part that is only fetched ahead:* the read asks for it afresh once it needs it (0085, point 5). If the mistake comes again then, the read ends with it.
   - *In the search for a number at which a new read can start,* the program gets the file's error. If the mistake leaves the search without a byte that it needs, the error has no such number: Spruit gives that search up at the first thing that goes wrong (0070, point 9).
   - *Whenever the program gets no error for the mistake itself,* Spruit's telemetry shows it, in the way and by the time that 0132, point 9, names. The same goes for an exception of `Ended` that doesn't count.
   - In Rust, a single request that such a mistake stops ends with an error of its own kind already (0132, point 6).
3. **In .NET, if memory is lacking to tell the hub that a connection or a receiver is closed, Spruit goes on without that.** The program hears what it would have heard otherwise.
   - *A connection that has to close* is closed all the same (0138, point 1). The hub then sees it break off.
   - *If a receiver that was given up can't be reported as closed* (0138, point 3), Spruit doesn't close the connection because of that. When it closes, and which reads share it, stays as 0138 says. The hub can go on counting that receiver as one of the five that a consumer group can have on a partition without owner levels.
   - In Rust, an allocation that fails there ends the process as a rule, so there is nothing to say (0130, point 13).

## Consequences

- **A program that cancels or sets a limit may never hear that memory was lacking.** Whether Spruit's telemetry shows that is still to be decided.
- **A mistake of Spruit's own in .NET no longer ends the whole program.** But one that would have passed by itself ends a read that needs the request.
- **If a mistake comes after a whole answer but before Spruit settles how the request ends, that answer isn't used.** Its events don't come out. A new read from the last checkpoint can bring them again, as long as the files with them can be read (0105). A program that keeps no checkpoint, and always begins at the newest event, doesn't get them. That is so with every error that ends a read.
- **The specification follows** in ITEM-24 and ITEM-25, with the code.

## Alternatives considered

- **For point 1: wait for the request that was given up, up to a limit.** The program would hear of most such failures. But each cancellation could take longer, and there would be one more limit.
- **For point 1: look once more, without waiting.** Chance would decide what the program hears.
- **For point 2: let the mistake go before a cancellation or the limit,** as an exception of the strategy does (0104, points 1 and 2). The program would hear of more mistakes. But a program that has cancelled expects the cancellation. As a rule, it goes before a request's errors (0099, point 7), and it goes before a mistake in the fetch of a token.
- **For point 2: let the mistake go before a lack of memory in `Ended`.** The mistake came first, and shows a fault in Spruit. But each other end of a request that isn't the strategy's fault gives way to a lack of memory there (0130, point 15).
- **For point 2: let an answer that has arrived whole count, as if there had been no mistake.** Its events would come out, and an exception of `Ended` would count as before. But after a mistake, something in Spruit isn't as it should be, and going on would rest on that. If a clock goes on failing, the next request fails at once.
- **For point 2: let Spruit try again.** A mistake that passes would cost only a try. But the waits and the limit depend on the clock that may have failed, and .NET would differ from Rust.
- **For point 3: close the whole connection if a receiver can't be reported as closed.** The receiver wouldn't outlast it, though we haven't measured how soon the hub frees the place then. But every other receiver on that connection would break, for the lack of memory of one read.
- **For point 3: keep what Spruit would tell the hub ready beforehand.** We have found no way that needs no memory at that moment. That is by reasoning, and not tried.
