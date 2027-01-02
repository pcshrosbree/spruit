# 0093. More exact rules for waiting and trying again

> *Requests that need a token before a try share it. Silence before the first byte counts like any other. Spruit's own strategy leaves ten seconds for another try wherever the time and storage's wait allow it. A search for an offset ends when a request that it needs fails. The record also says what counts when several things come together, what a retry strategy is told, and what an error says, where the records before it could be read in two ways.*

- **Status:** Superseded in part by [0107](0107-when-spruit-fetches-a-new-token-for-storage.md), [0111](0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md), [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md), [0133](0133-more-rare-moments-of-a-token.md), [0134](0134-asking-again-before-spruit-says-that-an-event-is-missing.md), [0137](0137-when-memory-runs-out-or-spruit-makes-a-mistake.md), [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md), [0146](0146-which-token-a-request-to-storage-goes-out-with.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0055](0055-where-a-read-can-start.md) (point 10) and [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (point 10), for a request that fails in a search for an offset; [0082](0082-more-ways-to-read-one-capture-file.md) (point 12), for a fault in a file that is read by its path; [0085](0085-how-long-spruit-waits-for-storage.md) (points 2, 5, 7, 9 and 16); [0086](0086-a-program-can-bring-its-own-retry-strategy.md) (points 5, 6 and 7); and [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (points 11, 12, 15, 18, 19 and 20)
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106)

## Context

Decisions 0085 to 0090 say how long Spruit waits for storage, when it tries again, and how a program brings a strategy of its own. A small model of these rules, and a separate reading of them, found places where two correct programs would behave differently. Some showed only when two requests, or two events in time, came together. The code for reading from storage rests on these rules, so they are made exact first.

A *request* is a page of a listing, a part of a file, or a file's properties, with all its tries. For a retry strategy, fetching a token before a try is a request too. The *limit* is the time that a request has, five minutes by default.

## Decision

### A token that several requests need

1. **Before a try, requests of one hub wait for the same token.** If one is being fetched already, a request that needs one joins that fetch. It goes on as long as one of them needs it. A cancellation, or the end of a limit, ends only the waiting of the request that it belongs to. If the token does not come, each of them has its own failure, and its own rules say what follows.
   - **For the strategy, the fetch is one request with a number of its own.** It has one sequence of calls to `WaitBefore`, `MaySend` and `Ended`, however many requests wait for it.
   - **The time left that the strategy is told** (point 17) is the longest that any of the waiting requests still has. If one of them has no limit, there is none.
   - **A wait that is too long for one request ends only that one,** with the same error as when its limit is over. The error gives the time and the tries of that request. *For example:* request A has 5 seconds left and B four minutes, and the strategy wants to wait 10 seconds before the next try for the token. A fails at once, and the fetch goes on for B. The same holds for a request that joins during such a wait: what counts is the rest of the wait. Only if the wait is too long for all of them does the fetch fail.
2. **A token that storage demands in the middle of a try belongs to that try alone,** as before (0090, point 6). It is never the shared one of point 1, and the strategy is not asked about it. Otherwise a circuit breaker could let one request through, and then hold back the token that this same request needs, without an end. If the token does not come, the try has failed, with "no token".

### When a try is given up

3. **After 30 seconds without a byte, a try has failed.** The time runs from when Spruit hands the request to the network, and begins again whenever bytes of the answer come. So connecting and the first byte share the first 30 seconds. Whether there is another try is for the other rules to say.
   - **Fetching a token has no such time,** before a try or in the middle of one. It is one call of the program's credential, and Spruit sees none of its bytes. A person may be signing in with a browser or on another device, and until the hub has had a token for storage once, a fetch that fails is not tried again (0085, point 11; 0087, point 6). So Spruit waits for the credential's answer or error as long as a request needs it. When the last such request is gone, Spruit stops waiting, and asks the credential to stop where that is possible.
   - **While a token is fetched in the middle of a try, the 30 seconds do not run.** They begin anew when Spruit sends the request again with the token.
4. **A certificate that is refused is a failure to connect.** Bytes that are not HTTP are an answer that broke off. The error says which it was, if the system tells it. **The name of the storage account counts as found** (0085, point 11) once the name server has given an address for it, also if connecting then fails. After a connection that was refused, for example, a missing name can be tried again.

### Waits near the end of the time

5. **A wait has to end before the limit.** One that would end exactly then is too long. If no time is left when a try has failed, the request has failed too, and the strategy is not asked again. The short wait after a "no" (0090, point 4) is Spruit's own and is never too long: if the limit comes first, the request ends then.
6. **Spruit's own strategy chooses its wait like this:**
   - It draws its own wait as before. If storage asks for a longer one, it takes that, and adds something at random: up to a fifth of it, or up to what still leaves ten seconds, if that is less. If nothing is left for it, it adds nothing.
   - If this wait would leave less than ten seconds, it shortens the wait so that ten seconds are left, also if the longer one would fit. It does so only if at least half a second is left for the wait itself, that is, with ten and a half seconds or more until the limit. If the shortened wait would be less than storage asks for, it waits exactly as long as storage asks.
   - If the wait now ends before the limit, Spruit waits that long. Otherwise the request fails at once.

   *For example,* Spruit has drawn 28 seconds:

   | Seconds left | Storage asks for | What Spruit does |
   | --- | --- | --- |
   | 32 | nothing | Waits 22, and not 28 |
   | 25 | nothing, or 12 | Waits 15 |
   | 25 | 18 | Waits 18 |
   | 25 | 25 | The request fails |
   | 10.5 | nothing | Waits 0.5 |
   | 10.4 | nothing | The request fails |
   | 8 | 5 | The request fails |

   Half a second is the shortest wait that Spruit's default draws. Without this bound, with just over ten seconds left, the shortened wait could be so short that a timer rounds it down to zero, and one try would follow the other at once.
7. **Spruit's own strategy remembers nothing of a request.** The rule that it shortens a wait only once for each request is dropped. What counts is the time that is left when it chooses a wait.

### What counts if things come together

8. **An answer that has arrived whole counts,** if Spruit has not yet acted on the end of the limit or on a cancellation. Spruit does not compare the times. So an answer that comes a moment after the limit can still count.
9. **A cancellation goes before the end of a limit,** as long as the error has not come out. A wait that does not fit (point 5) counts as the end of the limit here.
10. **A stream of the program's own that Spruit has asked to stop:** if the read still completes the block that Spruit is working on, the events that are due from it come first. If a fault in that block ends the read, that is the only error. Otherwise point 9 says what comes. An error that this read brings after Spruit has asked it to stop is not reported.

### Memory, and parts that are fetched ahead

11. **The limit also covers waiting for room in memory,** for a part or a page that is needed. Otherwise a request could wait for ever for memory that is never given back, for example by events that the program does not take, although the program has set a limit.
12. **The time of a part that is fetched ahead begins when Spruit has room for it.** Otherwise it could fail without a single try, only because the program is slow. Every request that needs room gets it before it starts or joins the fetch of a token.
13. **If such a part becomes needed while Spruit is still trying, it stays the same request.** The try or the wait that is under way goes on, and the number of the request and the count of failed tries stay. Only the full limit begins (0085, point 5). If it had failed before, the request that is made then is a new one.

### A search for an offset

14. **The first request that a search for an offset needs and that fails ends the read,** with the error of that request. That is so if its limit is over, whether storage was silent or answered 503 each time; if the strategy refuses it or gives up; if a wait does not fit; or if it ends with one of the failures after which Spruit can try again (0085, point 9; 0090, point 13), such as no token. It holds also if no try has gone out yet. A failure in fetching ahead does not count. A file that cannot be read for any other reason is passed over as before, such as one that is damaged, is gone, is in the archive tier, or that the program has no right to read. If the search then ends without the event, the error names those files.

### What a strategy is told

15. **The kind of a request for a file's properties is "reading a file".**
16. **The wait that storage asked for is what is left of it** at the moment of the question, and none once it has passed. Only the last failure counts: if storage asked for no wait there, there is none. **The time so far** counts from the request's start, which is when its limit begins, or would begin if it had one. For a page or a part that is needed, waiting for room and for a token is in it. For a part that is fetched ahead, it begins when there is room (point 12). For the fetch of a token, it begins with that fetch, and requests that join or leave do not change it. It goes on when a part that was fetched ahead becomes needed. `Ended` gets the same values as the last question before it.
17. **A strategy is also told how much time is left,** or that there is no limit. So Spruit's own strategy needs nothing that others do not have. It works in the same way behind a strategy that hands requests on to it: if the wait that it has worked out does not fit, it does not give up, but answers with that wait, and Spruit finds it too long. So the error is the same with a strategy in front of it and without one, and the one in front gets its `Ended`, with `Abandoned`.
18. **Trouble begins with a failed try** (0085, point 12). A strategy that only holds a request back is no trouble, and gives no warning. Neither does a token that has not come yet.

### When a strategy gives up or throws

19. **If a strategy gives up after failed tries, the error says so,** and gives the last failure and the count.
20. **If it refuses the request for a token, or gives up on it after failed tries, each request that needs the token fails with "no token".** The error adds which of the two it was, and gives the count of that request's own tries.
21. **If a strategy throws in .NET, the events that are due come first,** as before every other error, and then the exception. If `Ended` then throws too, the first exception stays (0090, point 11, named no order). The log names the second by its type alone, since its text can hold a secret. If the question was about a token that several requests wait for, the same exception goes to all of them.
22. **If `wait_before` or `may_send` panics in Rust,** a wait that was granted still gets its `ended`, as `Abandoned`. The program meets the panic in its next call to the stream, after the events that are due. If `ended` then panics too, as it can when the strategy's own lock is poisoned, the first panic stays. If the question was about a token that several requests wait for, one of their streams passes the panic on, and the others fail with "no token". Where a panic ends the process, none of this applies.

### Values

23. **In .NET, Spruit refuses a limit for storage that .NET's timers cannot take,** as for files (0090, point 15). The longest is 4,294,967,294 milliseconds, about 49 days. A longer wait of a strategy is kept, in several pieces.
24. **A limit is checked when the program sets it,** in Rust in the method that sets it.
25. **A bridge from a retry policy of the Azure SDK refuses a number of retries below zero,** when it is made.

### Files on a disk, and streams, in .NET

26. **If closing a file that Spruit opened by its path fails, its loop no longer counts among the 16** (0087). The system has answered, so nothing hangs. The program hears nothing of it, since .NET [does not look at whether closing worked](https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Private.CoreLib/src/System/Runtime/InteropServices/SafeHandle.cs#L267). That is from reading its source, not from a test. The program may still be unable to delete the file.
27. **The `TimeoutException` names the step and the limit for a stream too.** As before, it names a file only if there is one and its name can be shown (0090, point 22).
28. **In an asynchronous read of a path, Spruit reports a fault in the file only after it has looked at the file's length again and found it unchanged** (0080, point 6). Asking for the length is a step like the others, with the same limit.
    - The good events before the fault come out first, and Spruit asks only after that.
    - Before it asks, Spruit looks whether the program has cancelled. If it has, or if Spruit has already acted on the limit of another step, it does not ask, and the loop ends with that.
    - Otherwise the answer counts as in point 8, also if it is an I/O error or another length (0080, point 6). If Spruit acts on a cancellation or on the limit of this step before the answer has arrived, the loop ends with the cancellation, or with a `TimeoutException` that names this step. Between the two, point 9 holds.
    - If the loop ends with a cancellation or a `TimeoutException`, the fault is not reported, since Spruit cannot say yet what it is. This holds for every fault: in the header, in a block, and in an event that cannot be used.
    - A question that hangs stays behind and counts among the 16, like any other step.
    - For a stream of the program's own, nothing changes. If it gave its length at the start, Spruit asks for that again after a fault (0082, point 6), and the fault still goes before a cancellation (0082, point 12). `Length` is a plain property there: Spruit cannot interrupt it, and no limit covers it.

## Consequences

- **The end of one request leaves the others that wait for the same token as they are.**
- **A try that is silent from the start costs at most 30 seconds,** and not the whole limit. If connecting and the first byte together take longer, Spruit gives the try up, although the answer may be on its way. If that happens on every try, the request never succeeds. No such case is known, and none was measured.
- **A sign-in that hangs can use up the whole limit in one try,** for every request that waits for it, even if the sign-in service is back by then and the hub has had a token before. Without a limit, it holds the read until the program cancels. As long as no try has failed, there is no warning (point 18).
- **Without a limit, a sign-in that hangs in the middle of a try can hold up other requests too:** all those that a circuit breaker holds back while it waits for the outcome of that one try. A server that keeps sending single bytes has the same effect. With a limit, both end.
- **The last try can have little time,** if storage's wait ends just before the limit, or if Spruit chose its wait with less than ten and a half seconds left.
- **A shortened wait has no random part.** When Spruit shortens several waits to leave ten seconds, requests with the same limit in time can all try again at once. This can happen after an outage. If storage asks one of them for a longer wait, that one comes later. With the default, this concerns only waits that are chosen with less than 40 seconds left. To shorten by a random time would spread them, but bring more tries at the end.
- **With more than 10 and less than 10.5 seconds left, a long draw fails the request,** although ten seconds would have been enough for a try.
- **A request that shares a token can end early.** The strategy knows only the longest time that any request has. *For example:* A has four minutes left and B 25 seconds. Spruit waits 28 seconds before the next try for the token, and B fails at once. Alone, B would have waited 15 and tried again. With Spruit's own waits, a request ends at most 30 seconds before its limit in this way. A strategy of the program's own can make it more. And a shared wait that just fits can leave a request almost no time for the last try.
- **Room stays taken while a request waits for its token.** So a sign-in that hangs can keep other requests waiting for memory.
- **In an outage, a search for an offset ends with the first needed request that fails,** and not after all files. If only that file fails and the event stands in a later one, the program has to try again.
- **If Spruit acts on a cancellation or on the limit before it knows the length of a faulty file on a disk, the program does not hear of the fault.** Another loop over the same file meets it again, as long as the file has not changed.
- **A strategy gets one more value.** Strategies that do not look at it stay as they are.
- **A model and readings found nearly all of these places.** Only point 28 comes from work on code, that for files on a disk. The tests of the first code for storage have to hold the others in place.

**Not settled here:**

- **Rare cases of a strategy that throws:** if `Ended` throws after an answer that brought events, or for a token that several requests share; if two granted waits have to end at the same time; and in Rust, if the stream that was to pass a panic on is dropped first.
- **What a cancellation leaves out in a read from storage:** whether events that have already arrived still come, and whether it goes before an error that is not the end of a limit.
- **An optional check of the other source:** when its clock starts, and what a failure means there (0085).
- **When trouble begins and ends if several requests are under way** (0085).
- **What follows if a strategy throws while the read is ending anyway,** or for a request that the read may not need (0090).
- **When exactly `request.retried` is written, and how the tries for a token are counted** (0086, 0090).
- **The bridges:** later changes of `RetryOptions`, their exceptions, and the wait that a policy for the hub takes itself (0088).
- **How long the short wait after a "no" is** (0090).

## Alternatives considered

- **A token for each request.** Nothing would be shared, and a cancellation could disturb nobody. But a program that starts with many partitions would ask the sign-in service once for each.
- **A time limit for fetching a token,** such as 60 seconds. Once the hub has had a token for storage, it could leave time for another try when a sign-in hangs. But it could cut short a person who is signing in, and before that first token there is no second try.
- **A longer time for the first byte.** It would be one more number, and leave time for fewer tries.
- **To tell the strategy the shortest time that any request has,** if they share a token. A wait that fits that time fits all of them. But if the chosen wait had to fit all of them, one request with little time left could end the fetch for all others. To ask the strategy twice would give it two waits for one try.
- **To shorten only a wait that does not fit.** With 25 seconds left, a draw of 24.9 would then leave the last try a tenth of a second, and a draw of 25 would leave it ten.
- **To fail if shortening Spruit's own wait would undercut storage's.** That was the rule. The read then fails although storage has said when to come back.
- **To take storage's short wait in the last ten seconds too.** If storage asks for one second each time, a request would then try once a second until its time is up, just when storage is busy. To allow it only once would need a memory of each request, which Spruit's own strategy does without.
- **To go on with a search for an offset after a failed request.** That was the rule. It finds the event if only one file fails and the event stands in a later one. But in an outage, each further file can take the whole limit.
- **To wait for the file's length although the program has cancelled.** The program would hear of the fault. But on a drive that hangs, the loop would go on until the limit, or without an end if there is none.
- **To report the fault without a look at the length.** The error would call a file damaged that has perhaps only changed.
- **To tell a strategy nothing about the time that is left.** Then Spruit's own could not shorten a wait behind a strategy that hands requests on to it.
