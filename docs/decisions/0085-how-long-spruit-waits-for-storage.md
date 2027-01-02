# 0085. How long Spruit waits for storage, and how a program stops it

> *When a read needs something from storage, Spruit tries for five minutes to get it, unless the program sets another time or chooses to wait without a limit. A quiet hub is no outage, and has no limit. In .NET a program cancels with a token, in Rust by dropping. In what form a program brings a retry strategy of its own is still open.*

- **Status:** Superseded in part by [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md), [0107](0107-when-spruit-fetches-a-new-token-for-storage.md), [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md), [0133](0133-more-rare-moments-of-a-token.md), [0146](0146-which-token-a-request-to-storage-goes-out-with.md), [0157](0157-a-lack-of-memory-while-spruit-ends-a-request-to-storage.md), [0186](0186-the-look-into-the-files-at-a-lost-place.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0072](0072-the-storage-library.md) (point 3, one budget for all tries of a part) and [0082](0082-more-ways-to-read-one-capture-file.md) (point 12, the sentence that Spruit leaves no open or read behind)
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106)

## Context

Most programs that use Spruit read from remote services. An outage there must not leave a program waiting without an end, unless it chose that. But a limit must not end a read that only waits for the next event, and it must not make the interface complicated.

[Decision 0072](0072-the-storage-library.md) switched off the storage libraries' own retries and gave Spruit one rule for all of them. What that rule is by default stayed open. The limit and the retries belong together: a limit ends the tries.

None of the times in this record has been tested against Azure. Once they have been measured, they are decided again.

## Decision

### What has a limit

1. **An answer is due, and an event is not.** The limit counts when Spruit has asked storage for a page of the list of files or for a part of a file, with the token for it. It counts also when Spruit lists again to look for new files. It does not count between two such listings, or while Spruit waits for new events, and a whole read has none.
2. **It is five minutes by default,** for each page and each part by itself. It covers all tries, the waits between them and the token. So a part that takes longer than that fails, even if bytes keep coming.
3. **The setting is `StorageTimeout` in .NET and `storage_timeout` in Rust,** plain data among the settings of a hub. A program that wants no limit says so: `Timeout.InfiniteTimeSpan` in .NET, and `None` in Rust.
4. **The clock starts when the program asks for an item that needs the page or the part,** and then runs without a pause, through all tries. If it shows only later that the item needs one, such as the next part of a file, its clock starts then. In a group that carries on without a partition, it runs also while the program works on events of others. A program that gives up its own wait for the next item changes nothing ([decision 0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md), point 7).
5. **A part that Spruit fetches ahead of that has a time of its own, of the same length.** If that fails, there is no error: Spruit stops, and tries afresh when the part is needed. The full limit begins then, also if Spruit is still trying at that moment. So a part can be tried for up to twice the limit. A page of a list has one time only.
6. **Shorter limits still hold,** such as the reader's answer time ([decision 0067](0067-the-readers-set-times.md)). If such a time ends first, its own rule says what follows.

### What comes out

7. **When the time is up, the request has failed.** If the read needs it, the events that are due before it come first, and then the error of a failed request, which says how long and how often Spruit tried. A list with a missing page never counts as a whole one. If the request was only for a check that Spruit makes by choice, the read goes on.
8. **That error is never an `OperationCanceledException`,** which would look like the program's own cancellation.

### The retries

9. **Spruit tries again** after 30 seconds without a connection or without a further byte, after an answer that broke off, if it gets no token or does not find the name of the storage account, and after the HTTP answers 408, 429, 500, 502, 503 and 504. Every other answer that is no success fails at once. The second request that signing in can need is no retry, as before (decision 0072, point 5).
10. **The waits** are at most 1 second at first and double up to 30. Each is a random time between half of that and the whole. If storage names a longer wait, Spruit keeps to it. If a wait would go beyond the limit, the request fails at once. These are Spruit's defaults. That a program can replace the rule stands in decision 0072.
11. **Two of these failures are not tried again until the thing has worked once:** that Spruit gets no token, and that the name of the storage account is not found. Each counts by itself. The others of point 9 are tried again from the start.
12. **An operator hears of it.** After 30 seconds of trouble, there is one warning in the log for each partition, `storage.unavailable`, and one entry when all its requests work again, `storage.recovered`. If the read ends first, there is no second entry.

### Cancelling

13. **In .NET, every asynchronous call takes a `CancellationToken`,** and it ends a read's wait for storage at once. Spruit links it with a token that fires when the time is up, and tells the two apart. A run still finishes its work first ([decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md)).
14. **In Rust, a program cancels by dropping,** and Spruit takes no token. Dropping the stream ends the read. Dropping only the wait for the next batch loses nothing ([decision 0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md)). Only a run takes a signal, since it finishes its work first.

### A file on a disk, or the program's own stream, in .NET

15. **The asynchronous calls of decision 0082 have a limit of five minutes for each step:** opening, checking and each read. A second form of each call takes another limit, or none: `ReadEventsFromFileAsync(path, timeout, cancellationToken)`, and the same for a stream. The calls of decision 0082 keep their form. When the time is up, the loop ends with a `TimeoutException`, and nothing is tried again.
16. **For a path, the loop ends at once** when the time is up or the program cancels. If the block that Spruit is working on has fully arrived, the events that are due from it still come first, as in decision 0082, point 12. If a fault in it ends the loop, that is the only error. The step that hangs stays behind, with a thread, its memory and the open file, until the system gives it back. Beyond a fixed number of these, new calls fail at once.
17. **For the program's own stream, Spruit asks the step to stop and waits until it has,** also when the time is up, as decision 0082 says of a cancellation. The program may close the stream after the loop, or read on, so nothing may still be reading it.
18. **The plain calls have no limit,** in either language.

## Consequences

- **With the default limit, Spruit tries for up to five minutes once a page or a part is needed.** If the request fails and that ends the read, the program gets the error after the events before it, when it asks for the next item. Until then, a group waits, or carries on without the partition if it is set so.
- **A program that starts just when the token service is away fails at once.**
- **An outage that hits 32 partitions gives 32 warnings.**
- **A stream of the program's own that does not listen to the token can still hold the loop,** and so can a handler that does not. A plain call cannot be stopped at all. The documentation says so.
- **The specification** says which requests are tried again, how long, and what follows. The other rules on a failed request stay as they are.

**Not settled here:**

- **A retry strategy of the program's own:** its form, from which release on there is one, and whether it may shorten a wait that storage asks for. And what else is reported of each retry, beyond the counts and log events that [Telemetry](../design/telemetry.md) has.
- **How long Spruit remembers that a token or the account's name has worked** (point 11), and whether the reads of a hub share that.
- **When exactly the trouble of point 12 begins and ends,** if several requests are under way or one is given up. That comes with the first code.
- **The limits of the live hub.** One wait there has no end today: if Capture has stalled and the hub does not answer the switch to it ([#40](https://github.com/pcshrosbree/spruit/issues/40)).
- **The limits of a store for checkpoints and of a coordinator.** They come with their design.
- **How many steps can stay behind** by point 16, which calls count together, how Spruit keeps to that number if many steps hang at the same time, and what error a refused call gives.
- **Whether a try that is under way goes on,** when a part that is fetched ahead becomes needed, or a new one begins. A new one can raise the count of requests (decision 0072, point 6).
- **A request that no item needs,** such as one for a check by choice: the limit holds for it, and when its clock starts is open.
- **A check by choice:** whether it counts as failed or as abandoned if the limit ends it, and what any other failure means there.
- **What comes out if the look at a file's length hangs** that decision 0080, point 6, asks for before an error in the file.

## Alternatives considered

- **Thirty seconds by default.** Storage can be busy for longer than that. The read would end, and one silent connection would use up the whole time without a second try.
- **No limit by default.** An outage could keep a program waiting for days without a word.
- **One clock from the first request for a part.** It is simpler, and a part has one budget. But a program that works for six minutes on one batch could get an error for an outage that is long over.
- **`Timeout` for storage and the hub alike.** One value would have to be right for both.
- **To try again also if it never worked.** A program with a mistyped name would hear of it only after five minutes.
- **Only counts and log entries at the lowest level.** Without metrics, an outage would look like a quiet partition.
- **For a path: to ask the step to stop and wait for it.** No step would stay behind. But a network drive that hangs could hold the loop without an end, even after a cancellation.
- **A `CancellationToken` of `tokio-util` in each Rust call.** It would be one more public dependency, for what `tokio::select!` does already.

## References

- [Coalesce cancellation tokens from timeouts](https://learn.microsoft.com/dotnet/standard/asynchronous-programming-patterns/coalesce-cancellation-tokens-from-timeouts), on how a .NET library links a program's token with a limit.
- [`tokio::time::timeout`](https://docs.rs/tokio/latest/tokio/time/fn.timeout.html): dropping the future cancels it.
