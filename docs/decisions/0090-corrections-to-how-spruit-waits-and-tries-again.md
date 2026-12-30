# 0090. Corrections to how Spruit waits and tries again

> *A retry strategy can now hold a request back after its wait, so a circuit breaker can let one request through and wait for its outcome. This record also says what Spruit tells a strategy, corrects two of the default waits, and settles for asynchronous file reads in .NET on which threads they run, what holds for closing the file, and which error a refused read gives.*

- **Status:** Superseded in part by [0093](0093-more-exact-rules-for-waiting-and-trying-again.md), [0107](0107-when-spruit-fetches-a-new-token-for-storage.md), [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md), [0130](0130-more-exact-rules-for-reading-files-from-storage.md), [0133](0133-more-rare-moments-of-a-token.md), [0146](0146-which-token-a-request-to-storage-goes-out-with.md), [0148](0148-when-memory-runs-out-while-a-hubs-token-is-fetched.md) and [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md)
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0085](0085-how-long-spruit-waits-for-storage.md) (points 9, 10, 15 and 16), [0086](0086-a-program-can-bring-its-own-retry-strategy.md) (points 1, 2, 4, 5, 7 and 14, and what it says of a circuit breaker under "Consequences") and [0087](0087-when-a-file-read-is-refused-and-how-long-a-success-counts.md) (points 1 and 3)
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106)

## Context

The usual circuit breaker stops all requests when a service is down. After a pause it lets one through, and it opens the way for the rest only if that one succeeds.

[Decision 0086](0086-a-program-can-bring-its-own-retry-strategy.md) says that such a breaker "needs more code". **That is wrong: with the interface of 0086 it cannot be written.** There are two reasons:

- **Two first tries look alike.** If an old one ends late, the breaker takes it for the one that it let through.
- **Spruit does not ask again after a wait.** So when the pause is over, all requests that wait go out together.

A review of the design found this before any of it was built. It also found that 0086 says too little about what a strategy is told, and that two of the default waits of [decision 0085](0085-how-long-spruit-waits-for-storage.md) do harm in an outage. For files on a disk in .NET, 0085 and [0087](0087-when-a-file-read-is-refused-and-how-long-a-success-counts.md) had left some points open.

Nothing of this is built yet. All names in this record are placeholders, but for `TooManyPendingReadsException`.

## Decision

### A strategy can hold a request back

1. **Each request has a number.** It is unique in the process and stays the same over all tries of the request. A strategy gets it with everything else that decision 0086 names. With the number and the count of failed tries, a strategy finds the `Ended` that belongs to a try. Both stay as they are until that `Ended` has come.
2. **There is one more method, and nobody has to write it.** Spruit calls it right after each wait that the strategy has granted, also before a first try and after a wait of zero, unless the request has ended meanwhile. The answer says whether the try may go out. In both languages the method has a body that says yes. In Rust, a closure says yes too, and an `Arc` passes the question on to the strategy in it.

   ```csharp
   public interface IRetryStrategy
   {
       TimeSpan? WaitBefore(RetryContext next);                  // null: give up
       bool MaySend(RetryContext next) => true;                  // false: Spruit asks WaitBefore again
       void Ended(RetryContext what, TryResult result) { }
   }
   ```

   ```rust
   pub trait RetryStrategy: Send + Sync {
       fn wait_before(&self, next: &RetryContext) -> Option<Duration>;   // None: give up
       fn may_send(&self, next: &RetryContext) -> bool { true }          // false: Spruit asks wait_before again
       fn ended(&self, what: &RetryContext, result: TryResult) {}
   }
   ```

3. **After a "no", nothing goes out.** Spruit tells the strategy that this wait ended as `Abandoned`, waits a little, and then asks `WaitBefore` again. The number and the count of failed tries stay the same.
4. **The short wait after a "no" is Spruit's own,** and no strategy can switch it off. So one that always says "no" cannot keep a processor busy. It holds the request until the limit is over, or without an end if the program has set none.
5. **Spruit has the token before it asks about a request that needs one,** and also the room in memory that decision 0072, point 10, reserves. The request for the token asks the strategy as well, by itself and earlier. Without this rule, a breaker could let a request through that then waits for its token, while the breaker holds the token back until that request has ended. The same could happen with memory that another waiting request holds. If a token runs out during a wait, Spruit gets a new one before it calls `MaySend`, within the same limit. If it cannot get one, the request that needed it fails without a call of `MaySend`, and its wait ends as `Abandoned`, since no try of its own went out. The tries for the token have results of their own, by point 7.
6. **After a "yes", a try waits for nothing that the strategy can hold back.** A token that signing in demands in the middle of a try ([decision 0072](0072-the-storage-library.md), point 5) belongs to that try. The strategy is not asked about it, and it does not wait for another request's token.

### What a strategy is told

7. **The three results mean this:**

   | Result | When |
   | --- | --- |
   | `Failed` | One of the failures came for which Spruit tries again: those of decision 0085, point 9, and of point 13 below, such as no connection, no token, a download that broke off, or HTTP 503. It is the same if Spruit does not try again this time, for example because it has never had a token |
   | `Answered` | Every other answer, also "not found" or "forbidden". The service is alive, so a deleted file does not open a breaker |
   | `Abandoned` | The wait or the try was given up before its outcome was known: the program cancelled, the read ended for another reason, the limit was over, or the strategy itself said "no" |

   A failure or an answer that ends the read keeps its own result.
8. **Every wait that a strategy grants gets exactly one `Ended`,** with the same number and the same count of failed tries. It comes after `MaySend`, if that was called, and before the next `WaitBefore` for the same request. In Rust it comes also if the program drops the stream. It can then come after the drop, and on another thread.
9. **It comes as soon as the try has ended or been given up,** and not only when the program asks for its next item. In Rust that is as soon as the runtime can run it. Otherwise a program that is busy with one partition could hold up all others behind a breaker. In Rust, a request that is under way therefore goes on while nobody polls the stream, and its limit runs on.
10. **A wait below zero counts as zero.** In .NET, a wait of -1 ms would otherwise have no end.
11. **If a method of a strategy throws in .NET, for a request that the read needs, the read ends with that error,** and the request is not tried again. If `MaySend` throws, the granted wait still gets its `Ended`, as `Abandoned`. In Rust, `ended` must not panic. It can run while something is dropped, and a panic during another one ends the process. The documentation says so.

### The default waits

12. **Two corrections to Spruit's own strategy.** A strategy of the program's own keeps its word: Spruit neither shortens nor lengthens its waits.
    - **The last wait is cut once.** If a wait would go beyond the limit and more than ten seconds are left, Spruit shortens it, so that one more try goes out ten seconds before the limit. It does not do so if storage has asked for a longer wait than that. The cut happens once for each request. After that, a wait that would go beyond the limit fails the request at once, as before.
    - **If storage asks for a longer wait than Spruit's own would be, Spruit waits that long and up to a fifth more, at random,** as far as the limit allows. So requests that were all told to come back in 30 seconds do not come back in the same moment. Spruit never waits for less than storage has asked for. If that would go beyond the limit, the request fails at once.

### Which requests, which failures, which limits

13. **Every failure to connect can be tried again,** also a connection that is refused at once or breaks. So can a request that failed because a name server did not answer. "There is no such name" still has to wait until the name has been found once (decision 0085, point 11). Where the system does not tell the two apart, that rule holds for both. The rest of the list in decision 0085, point 9, stays.
14. **A request for a file's properties follows the rules for a part of a file.**
15. **A limit has to be longer than zero.** Spruit refuses any other when the program sets it, for storage and for the asynchronous file calls. The value that means "no limit" stays: `Timeout.InfiniteTimeSpan` in .NET, `None` in Rust. The asynchronous file calls also refuse a limit that .NET's timers cannot take, which is one of more than about 49 days.
16. **The Rust types that a strategy gets are made so that they can grow** without breaking a program.

### Asynchronous reads of a file on a disk, in .NET

17. **Each loop over a path has a thread of its own,** on which Spruit makes all its calls for the file. A step that hangs then holds no thread that the rest of the program needs.
18. **Closing the file is a step too,** with the same limit as the others. A loop that has ended counts among the 16 of decision 0087 as long as a step of it has not come back, or a file that it opened is not closed. It counts once, also if a read hangs first and the closing after it.
19. **The loop waits for the closing,** up to the limit for one step, however it ends: when the file is read to its end, also one without events, after a fault or an I/O error, or when the program leaves it early. So a program can then delete or move the file, also on Windows. There are two exceptions: if the program has cancelled, or if the time for another step is up, the loop does not wait.
20. **If the time for the closing runs out, that is no error of its own.** The loop ends as it would have: without an error, or with the one that it had already. If the program cancels during the closing, the wait ends at once, and that changes nothing else in how the loop ends. In both cases the loop counts among the 16 until the file is closed. The program may then still be unable to delete it.
21. **The refusal at 16 has a type of its own, `TooManyPendingReadsException`,** derived from `IOException`. When it comes stays as in decision 0087. The words of its message are open there, and have to fit a file that is still to be closed too.
22. **The `TimeoutException` names the step, the limit, and the file,** if the file's name can be shown ([CAP-33](../../spec/capture-file.md#errors)).

## Consequences

- **A strategy for Fibonacci waits stays as it is,** in Rust also as a closure. There is one more method to read about.
- **A strategy that hands requests on to another one has to pass on all three methods.** If it leaves out `MaySend`, the other one's "no" is lost.
- **A breaker chooses the one request in `MaySend`,** and not in `WaitBefore`, under the same lock with which it answers. It remembers the number and the count of failed tries, and then looks only at the `Ended` with these two. `Answered` opens the way for the others, also for a file that is missing. After `Failed` or `Abandoned`, the breaker lets another one through later.
- **A token that comes says nothing about storage.** A breaker that does not look at the kind of the request can take the one for the other, and let requests through while storage is still down.
- **The metric for a strategy's waits also counts the short wait after a "no"** ([Telemetry](../design/telemetry.md)).
- **Reads in Rust need tasks of their own** for the requests that are under way, by point 9. The channels of [decision 0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) between the reader's stages fit that.
- **In a trial, 32 requests ran side by side** while storage was down, without Spruit and with scaled times. The simple breaker, which 0086 allows, sent 64 to 96 requests in eight runs, up to 32 at once. A breaker with the new method sent 3, one at a time.
- **The last tries of many requests can come together,** ten seconds before their limits. And the cut helps only so far. In a simulation of 32 requests, an outage of 4 minutes 45 failed about 11 of them before and none after. One of 4 minutes 54 still failed about 24.
- **A program that reads 200 files side by side has 200 threads for it.** On Linux they took 13 to 35 MB together, by an estimate. The documentation says so.
- **The end of a loop over a path can take as long as the limit for one step,** if closing hangs, and has no end if the program has set no limit. An error can come later by that time, and so can the end of a loop that the program leaves early.
- **In Rust, a program that blocks the only thread of its runtime stops the requests too,** and with them what a breaker hears. The documentation says so.
- **Who catches `IOException` still catches the refusal at 16.** Who wants to wait and try again can tell it from a fault of the disk without reading its text.

**Not settled here:**

- **All names but `TooManyPendingReadsException`.**
- **How long the short wait of point 4 is.** That comes with the first code for storage. It is to be well below a second.
- **What follows if a strategy throws while the read is ending anyway, or for a request that the read may not need,** such as one for a part that is fetched ahead.
- **Whether the count of failed tries and the time so far begin anew** when a part that is fetched ahead becomes needed. If they do, it is a new request with a new number, so that no old `Ended` is taken for a new try.
- **How the default keeps its cut of the last wait if a strategy hands requests on to it.** Spruit then gets only a time, and has to tell the default's from one that the strategy chose itself.
- **Whether a strategy is told how much time is left.** It can be added later.
- **Which waits the log entry `request.retried` includes after a "no".** When it is written, whether it gives the wait that was asked for or the one that passed, and what it says of one that is broken off, is open since decision 0086.
- **What follows if closing itself fails,** and not only takes too long.
- **What else 0085 and 0086 left open,** where this record does not name it.

## Alternatives considered

- **Only the number, without the new method.** A breaker could let one request through and refuse the others. But a refusal ends their reads, and the breaker could not keep them waiting.
- **Neither, and only the correction of 0086.** A breaker could space the requests that wait. In the trial that sent 23, but the last one was done after 196 scaled seconds, against 134.
- **To ask `WaitBefore` again after each wait.** Decision 0086 says why not: a strategy that only spaces retries would never get to send.
- **To leave what a strategy is told to the first code.** The questions would come back one by one, and a breaker rests on the answers.
- **.NET's shared threads for the reads of a path.** Healthy reads would need no extra thread. But steps that hang keep the shared ones, and other work in the program waits: up to 84 seconds in a trial with 100 steps that hung, against 10 ms at most with threads of their own.
- **A fixed number of threads of Spruit's own.** Healthy reads would queue behind steps that hang.
- **A loop that does not wait for the closing.** It ends sooner. But a program on Windows that deletes the file at once can fail, and closings that hang are counted nowhere.
- **A plain `IOException` for the refusal at 16.** A program could tell it from a fault of the disk only by its text.
