# 0104. Rare moments of a storage request

> *Seven answers for moments that no rule settled. An exception of the program's own retry strategy reaches the program, also after a cancellation, unless the request was failing already. After a cancellation, a read still gives out the events of the block that it is working on, if that is complete. If storage answers a request for a list of files with something that is no list, the request fails at once.*

- **Status:** Superseded in part by [0126](0126-rare-moments-of-a-token-for-storage.md), [0130](0130-more-exact-rules-for-reading-files-from-storage.md), [0137](0137-when-memory-runs-out-or-spruit-makes-a-mistake.md), [0157](0157-a-lack-of-memory-while-spruit-ends-a-request-to-storage.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Adds to:** [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 9), [0085](0085-how-long-spruit-waits-for-storage.md) (points 9 and 13), [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (point 11), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (points 8, 9, 10 and 21) and [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md) (point 7, and the first question under "Still open")
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106), in part

## Context

A *strategy* is the program's own retry strategy. Spruit asks it before each try how long to wait (`WaitBefore`) and whether the try may go out (`MaySend`). Afterwards it tells it what came of the wait (`Ended`). The *limit* is the time that a request has for all its tries.

The [shared retry cases](../../testdata/retry/README.md) named moments that no case could ask for, because the decisions left them open or could be read in two ways. Decision 0099 left open which events still come out after a cancellation. And no rule said what an answer with the status 200 is, if it holds no list of files.

*For example,* a strategy has a mistake, and `WaitBefore` throws. Before the program has received that exception, it cancels. Does it get the exception or the cancellation?

## Decision

The names are those of .NET. In Rust, a panic takes the place of an exception, and a program cancels by dropping the stream, after which nothing comes out. So what the program gets after a cancellation is about .NET. All this is for a request that the read of one partition needs.

### The strategy throws or gives up

1. **If a request has ended with an exception of the strategy, a cancellation does not replace it.** The program gets the exception, also if it cancels before it has received it. It shows a mistake in the program's own code.
2. **If the limit ends or the program cancels while `WaitBefore` or `MaySend` runs, and that call then throws, the exception counts.** If the limit ends while `WaitBefore` runs, and it then gives up, the error says that the strategy refused the request or gave up. If the call returns in any other way, the limit or the cancellation counts, as before. If the program cancels and `WaitBefore` gives up, the cancellation counts, also as before (0099, point 7).
3. **If Spruit reports a try as answered, and `Ended` then throws, the request ends with that exception, and the answer is not used.** Events from earlier answers that are due come out first. "Answered" includes an answer such as 404, but not one that Spruit tries again, such as 503. All this holds also if the limit was over or the program had cancelled when Spruit took the answer, since the answer counted (0093, point 8). In Rust, `ended` must not panic, as before.
4. **If a token has run out, no new one has come, and `Ended` then throws, the program gets the error about the token.** The exception goes only to the log, by its type. Decision 0099 says the same for a request that is ending because of the limit, a cancellation or a failure after which Spruit does not try again. In Rust, Spruit catches the panic for this too. A cancellation still goes before the error about the token.
5. **What counts is what Spruit has found before it calls `Ended`.** After a failure that allows another try, it looks at the limit before that call, and at a cancellation only after it. So if the program has cancelled by then, and `Ended` throws, the exception counts, as in point 1. If the limit ends only while `Ended` runs, and it throws, the exception counts too.

### A failure at the limit

6. **If a try has failed in a way that allows no other try, the error says how, also if the limit is over by then.** An example is a name of the account that was never found. The strategy hears that the try failed. If the program has cancelled, it gets the cancellation, as before, and the strategy still hears that the try failed. All this holds if Spruit sees the failure before it acts on the limit or the cancellation.

### Cancelling a read from storage

7. **If all bytes of the block that Spruit is working on are there, all its events that are due still come out, with any gap item before them, and a fault in it is reported.** That includes the bytes of an answer that still counts (0093, point 8). Spruit looks at the cancellation before it begins a block, and does not begin another one, even if its bytes are in memory. If bytes of the block are missing, the cancellation ends the read at once. But if an exception of the strategy has ended the request for them, that comes out, as point 1 says.
   - It is the rule that decision 0093, point 10, gives for a stream of the program's own.
   - After an error, Spruit looks for a number at which a new read can start (0070, point 9). A cancellation ends that search. The error then gives the number only if Spruit has it already.

### An answer that is no list of files

8. **If storage answers a request for a page of the list of files with any status of success, and Spruit can't read the answer as one whole page, the request fails at once.** That can be a page of a proxy, or a list that was cut in a way that HTTP does not show. An answer that breaks off, so that HTTP shows it, is tried again as before. The error says what is wrong, and is of the kind "somebody has to act" (0070, point 2). The strategy hears "answered". Such an answer never counts as an empty list.

## Consequences

- **Points 1 to 6 are how a request already ends in the code of both libraries.** New shared cases show them, some for .NET alone. The entry in the log of point 4 is not written yet.
- **Points 7 and 8 have no code yet.** They come first, because the reading from storage rests on them.
- **A good answer is thrown away if `Ended` throws after it.** A read that starts again fetches it again.
- **Some events can still come after a cancellation,** at most those of one block.
- **A wrong address or proxy shows at once,** and not after five minutes. If the trouble would have passed by itself, the read has ended all the same, and the program has to start it again.

**Not settled here:**

- **The name of the error for an answer that is no list** ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
- **An exception of the strategy for a request that the read may not need,** such as one for a part that is fetched ahead, or for a check by choice. Decision 0090 left that open, and it stays so.
- **An exception of `Ended` for a token that several requests share.**

What a merged stream does after a cancellation stays as [MERGE-17](../../spec/merge.md#items-of-the-merged-stream) has it.

## Alternatives considered

- **A cancellation goes before an exception of the strategy.** There would be one rule for every error of a request. But the mistake would show only in the log.
- **After a whole answer, the exception of `Ended` goes only to the log.** The answer would be used. But a broken strategy could go unnoticed for a long time.
- **No event after a cancellation.** It would be a second rule beside the one for a stream of the program's own.
- **All events that are in memory.** A stop could take long if the program is slow.
- **Try again after an answer that is no list.** It helps if a proxy is in trouble for a moment. But a wrong address could stay hidden for almost five minutes by default, and without a limit for ever.

## References

- [ITEM-24](../../spec/stream-items.md#requests-to-storage): the rules in full.
