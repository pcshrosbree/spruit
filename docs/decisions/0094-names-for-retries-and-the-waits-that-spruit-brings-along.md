# 0094. Names for retries, and the waits that Spruit brings along

> *The names for a retry strategy, for what it is told, and for the failures that Spruit can try again, in .NET and Rust. Spruit brings along one strategy, `Backoff`. It takes its waits from values that double, which is the default, from Fibonacci numbers at any scale, or from a function of the program's own. A program extends it by giving it a function, or by passing calls on to it, and does not derive from it.*

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Adds to:** [0086](0086-a-program-can-bring-its-own-retry-strategy.md), [0088](0088-retry-policies-of-the-azure-sdk-can-be-plugged-in.md), [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) and [0093](0093-more-exact-rules-for-waiting-and-trying-again.md), whose names were placeholders
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106)

## Context

Decisions 0085 to 0090 and 0093 say how long Spruit waits for storage, when it tries again, and how a program brings a strategy of its own. They left the names open. Decision 0086 also left open which strategies Spruit brings along, with which settings, and whether a program can derive from them. It expected the names after the first code for storage. They come earlier, because that code needs them.

Most programs do nothing here. Nothing of this is built yet.

## Decision

### The names

1. **These are the names:**

   | What it is | .NET | Rust, where it differs |
   | --- | --- | --- |
   | What a program implements | `IRetryStrategy` | The trait `RetryStrategy`, which closures implement too |
   | Its methods | `WaitBefore`, `MaySend`, `Ended` | `wait_before`, `may_send`, `ended` |
   | What each method is told | `RetryContext` | |
   | The number of the request | `RequestNumber` | `request_number` |
   | What the request is for | `Kind`: `RequestKind.ListFiles`, `.ReadFile` or `.GetToken` | `kind` |
   | How many tries have failed | `FailedTries` | `failed_tries` |
   | Why the last one failed | `LastFailure`, a `RetryFailure` (point 2). Empty if none has failed | `last_failure` |
   | The time since the request began | `Elapsed` | `elapsed` |
   | How much time is left | `TimeLeft`. Empty if there is no limit | `time_left` |
   | What is left of the wait that storage asked for | `RequestedWait`. Empty if there is none | `requested_wait` |
   | The HTTP status of the last failure, for some failures | `HttpStatus` (point 3) | `http_status` |
   | How a try ended | `TryResult.Answered`, `.Failed`, `.Abandoned` | |
   | Where a program gives the strategy | The parameter `storageRetry`, and later `liveRetry` | The methods `storage_retry` and `live_retry` |
   | The strategy that Spruit brings along | `Backoff` (points 4 to 9) | |
   | A retry policy of the Azure SDK as a strategy for storage | `AzureRetry.From(…)`, from a `DelayStrategy` or `RetryOptions` | `AzureRetry::from(…)`, from an `Arc` of a type that implements `azure_core`'s `RetryPolicy` |

   `ReadFile` also stands for asking for a file's properties. An answer such as 404 counts as `Answered`. Azure.Core's class `RetryPolicy` cannot be used in .NET (0088).

2. **These are the failures after which Spruit can try again.** Decisions 0085, 0087, 0090 and 0093 have the rules.

   | `RetryFailure` | When |
   | --- | --- |
   | `NoConnection` | Connecting fails within the 30 seconds, also because a certificate is refused, or because a name server does not answer and the system says so |
   | `HostNotFound` | The name server says that there is no such name, or the system does not tell this from a name server that does not answer. Tried again only if this hub has found the name before |
   | `NoToken` | The credential gives no token. Tried again only if this hub has had a token for storage before |
   | `NoAnswer` | 30 seconds without a byte, the time for connecting included |
   | `BrokenOff` | A connection that was made breaks, or the answer is cut short or is not HTTP |
   | `Busy` | HTTP 429 or 503 |
   | `ServerError` | HTTP 408, 500, 502 or 504 |

3. **`HttpStatus` is new among the things that a strategy is told.** It has a value if the last failure was `Busy` or `ServerError`, and is empty after every other one. So a download that breaks off has none, although its answer began with a status. [Decision 0072](0072-the-storage-library.md) (point 11) allows a strategy to be told the status, and this says when it is. Like `LastFailure`, it is about the last try that had failed when Spruit asked. `Ended` gets the same values as the last question before it (0093, point 16). How the try has just ended is in its `TryResult` alone.

### `Backoff`

4. **Spruit brings along one strategy, `Backoff`, with three ways to make it.** Each gives a *ceiling* for the wait before the next try, and has a `longest`:

   | .NET | Rust | The ceiling after 1, 2, 3, 4, 5 failed tries |
   | --- | --- | --- |
   | `Backoff.Exponential(first, longest)` | `Backoff::exponential(first, longest)` | `first` times 1, 2, 4, 8, 16. It doubles each time |
   | `Backoff.Fibonacci(unit, longest)` | `Backoff::fibonacci(unit, longest)` | `unit` times 1, 1, 2, 3, 5. Each number is the sum of the two before it |
   | `Backoff.From(function, longest)` | `Backoff::from_fn(function, longest)` | What the function gives: a time, and never "give up". It gets the same `RetryContext` as a strategy |

   The default is `Backoff.Exponential` with 1 and 30 seconds. That is the strategy of decision 0085, with the rules of 0093, and nothing about it changes.
5. **A ceiling is never longer than `longest`.** Once the ceiling of `Exponential` or `Fibonacci` would be longer, it is `longest`, for every later try of the request too. If `first` or `unit` is already longer than `longest`, the ceiling is always `longest`. A longer time from the function is cut to `longest` each time. **Spruit's own calculation never overflows,** whatever the number of failed tries and the length of the times. If the random addition to storage's wait would go beyond the longest time that the type can hold, Spruit takes that longest time. What the program's function calculates is its own matter.

   *For example,* `Backoff.Fibonacci` with a unit of 0.2 seconds and a longest of 20 has these ceilings, in seconds: 0.2, 0.2, 0.4, 0.6, 1, 1.6, 2.6, 4.2, 6.8, 11, 17.8, and then 20 each time.
6. **All else is the same for all three,** and as decisions 0090 and 0093 have it for Spruit's own strategy:
   - The wait is a random time between half of the ceiling and the whole of it.
   - If storage asks for a longer wait than the one drawn, that one goes first, with a little more at random (0093, point 6). This can be longer than `longest`.
   - Near the limit, the rules of 0093, points 5 and 6, hold: with 10.5 seconds or more left, Spruit shortens a wait that would leave less than ten seconds, but never below what storage asks for. That does not depend on `longest`.
   - Before the first try there is no wait, and the function is not called. After that, it is called once for each question of `WaitBefore`, also if no try follows.
   - `MaySend` always says yes, and `Ended` does nothing.
7. **In .NET, a `first`, `unit` or `longest` below zero is refused** with an `ArgumentOutOfRangeException` when the `Backoff` is made. That includes `Timeout.InfiniteTimeSpan`, which .NET stores as a negative time. In Rust, a `Duration` cannot be negative.
8. **Zero is allowed.** With a `first`, `unit` or `longest` of zero, Spruit always draws a wait of zero. If storage asks for a wait, that still holds, with its random addition. A time below zero from the function counts as zero, as from any strategy (0090, point 10).
9. **`Backoff` never gives up.** If the wait that it has chosen by the rules of 0093 does not end before the limit, it answers with it all the same, and Spruit fails the request (0093, point 17).

### Extending it

10. **A program does not derive from `Backoff`.** The .NET class is sealed. There are two other ways, which are the same in both languages:
    - **The function can look at everything in the context.** This one has a ceiling of 2 seconds for a listing, and of 10 for all else:

      ```csharp
      var byKind = Backoff.From(next => TimeSpan.FromSeconds(next.Kind == RequestKind.ListFiles ? 2 : 10), longest: TimeSpan.FromSeconds(30));
      ```

    - **A strategy of the program's own can pass calls on** to a `Backoff`, and change what it wants. It passes on all three methods (0090).

## Consequences

- **"Give up" is not a pause.** A strategy that answers `null`, or `None` in Rust, fails the request, and if the read needs it, the read ends. A circuit breaker that wants to wait answers `MaySend` with no. The documentation has to say so plainly.
- **With `Fibonacci`, the first two ceilings are the same.** That is how the numbers begin.
- **`Fibonacci` is one more thing to document and test** in both languages. Other kinds of waits need no such thing: a program writes them as a function.
- **With zero, many tries can follow each other at once,** as long as storage fails in a way that allows another try and names no wait. Only the limit bounds that. If the program has set none, it goes on until a request succeeds, a failure allows no other try, or the program cancels. The documentation warns of it.
- **Two hubs can have two strategies,** for example for storage accounts on different tiers (0086, point 12).
- **The names can still change until the first release.**
- **The API sketch follows** in a change of its own.

**What was tried:** small programs with stand-ins for these types, in C#, F# and Rust. No request was made. In C#, `Backoff` had the rules near the limit inside, as 0093 has them now, and gave the expected waits. An earlier trial, with the rules as they were before, also had a strategy that passes calls on. The ceilings of `Exponential` and `Fibonacci` were compared between C# and Rust for six pairs of a unit and a longest, each at 16 counts of failed tries, the greatest 2,147,483,647. They agreed to the millisecond. `AzureRetry` was not tried.

**Not settled here:**

- **The name of the bridge for the live hub.** Decision 0088 calls it `AzureSdkRetry`, which is easy to take for `AzureRetry`. It is in a package of its own, which comes with the live reader, and gets its name then.
- **The names of the further arguments of `AzureRetry.From`,** such as that for the greatest number of retries, which decision 0088 asks for beside a `DelayStrategy`.
- **What happens when `FailedTries` reaches the greatest value of its type,** and which types the numbers in the context have.
- **How a program makes a `RetryContext`** to test a strategy of its own. That belongs to the testing packages ([decision 0060](0060-the-testing-packages-and-their-reach.md)).
- **What else 0086, 0088, 0090 and 0093 leave open,** where this record does not name it.

## Alternatives considered

- **No Fibonacci waits by name, but an example in the documentation.** Spruit would have less to keep. But each program that wants them would copy a small function, and have to see to its overflow.
- **Only the default, without settings.** Whoever wants other waits would write a strategy, and would have to think of the random part, of what storage asks for, and of the limit.
- **To let a .NET class derive from `Backoff`.** What a derived class relies on would have to stay as it is in later versions, and .NET and Rust would go two ways.
- **To refuse a zero.** It would protect storage from a mistake. But a function can give zero too, and so can any strategy.
