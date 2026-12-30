# 0086. A program can bring its own retry strategy

> *A program can replace Spruit's waits between tries with a strategy of its own: a class that implements an interface in .NET, and a type or a closure that implements a trait in Rust. Spruit asks it before every try, tells it how each one ended, and reports every retry itself. Each hub has its own strategy for storage. A program that is content with the default does nothing.*

- **Status:** Superseded in part by [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md), [0133](0133-more-rare-moments-of-a-token.md) and [0146](0146-which-token-a-request-to-storage-goes-out-with.md)
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0072](0072-the-storage-library.md) (point 3, when Spruit asks the rule for retries)
- **Adds to:** [0085](0085-how-long-spruit-waits-for-storage.md), which left the form of a strategy open
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106)

## Context

Programs differ in how they want to retry. Waits that double are common, and some programs want Fibonacci waits, or a circuit breaker that stops asking for a while when a service is down. Spruit should support such strategies and not carry them all.

[Decision 0072](0072-the-storage-library.md) lets a program replace Spruit's rule for retries, and leaves open in what form. [Decision 0085](0085-how-long-spruit-waits-for-storage.md) has the default and the limit above it.

The Azure libraries differ in this. In .NET, storage has [a base class](https://github.com/Azure/azure-sdk-for-net/blob/11598634ace84b3bfdbed33231cf048dac70eb8b/sdk/core/Azure.Core/src/Pipeline/RetryPolicy.cs) whose methods can be overridden, and Event Hubs has [an abstract class](https://github.com/Azure/azure-sdk-for-net/blob/11598634ace84b3bfdbed33231cf048dac70eb8b/sdk/eventhub/Azure.Messaging.EventHubs/src/EventHubsRetryPolicy.cs). In Rust, storage has [a trait](https://github.com/Azure/azure-sdk-for-rust/blob/8a953ef10fe9b0fd8815dddcfefd813f4612d76f/sdk/core/typespec_client_core/src/http/policies/retry/mod.rs), and Event Hubs has [four settings](https://github.com/Azure/azure-sdk-for-rust/blob/8a953ef10fe9b0fd8815dddcfefd813f4612d76f/sdk/eventhubs/azure_messaging_eventhubs/src/common/retry.rs).

All names in this record are placeholders. The names will be decided separately, once the first code for storage works.

## Decision

### The form

1. **In .NET a strategy is an interface with two methods,** and the second has a body, so that it need not be written:

   ```csharp
   public interface IRetryStrategy
   {
       TimeSpan? WaitBefore(RetryContext next);                  // null: give up
       void Ended(RetryContext what, TryResult result) { }
   }
   ```

2. **In Rust it is a trait with the same two methods, and closures implement it too.** A closure stands for the first method. A shared strategy, in an `Arc`, implements the trait as well:

   ```rust
   pub trait RetryStrategy: Send + Sync {
       fn wait_before(&self, next: &RetryContext) -> Option<Duration>;   // None: give up
       fn ended(&self, what: &RetryContext, result: TryResult) {}
   }
   ```

3. **The program gives it where the hub is made,** beside the credential, since a hub's settings hold only plain data ([decision 0059](0059-a-hubs-settings-are-plain-data.md)).

### When Spruit asks

4. **Before every try, the first one too,** Spruit asks how long to wait. It asks once for each try, and not again after the wait. If the strategy gives up, the request fails at once, and no try goes out. If it does so before the first one, the error says that the strategy refused the request.
5. **Every wait that a strategy grants gets exactly one `Ended`,** also if the wait is zero. The result is `Answered`, `Failed`, or `Abandoned`. It is `Abandoned` if a cancellation or the limit kept the try from going out. That includes a granted wait that would go beyond the limit.
6. **A strategy is told** the kind of request (listing files, reading a file, getting a token), the kind of the last failure, the number of failed tries, the time so far, and the wait that storage asked for. It may choose a shorter wait than that. It gets no text of the library or of storage (decision 0072, point 11).

### What stays with Spruit

7. **The limit of decision 0085 stands above every strategy.** If a wait would go beyond it, the request fails at once. Spruit does the waiting, and looks at the limit and at a cancellation before it sends.
8. **Spruit decides which failures allow another try** (decision 0085, points 9 and 11). A strategy cannot make it repeat a request after any other, and it does not set how long one try may take.
9. **The methods have to return promptly.** Spruit cannot interrupt them.

### How many strategies there are

10. **There is one for each remote.** This record is about storage. The live hub gets the same form when it is designed, with a strategy of its own. Each has its default. A program can give the same object for both.
11. **One object serves all partitions of a hub,** as long as the hub is open. Several threads call it at once, so its state has to be safe for that. Waits that depend only on the number of failed tries need no state, since Spruit counts those.
12. **Each hub can have its own.** So two hubs can have two strategies, also in one group, and a program can treat a hub or a storage account on another tier in another way. The settings of a hub with Capture name one container (decision 0059), so all of its files are in one account, and one strategy is enough for them.
13. **There is no table of strategies for the kinds of requests.** A strategy knows the kind, and can hand the request on to another strategy. Spruit's own default can be used for that, so that it stays in force for the rest.

### What is reported

14. **Spruit reports every retry itself, whatever the strategy is:**
    - the count of requests, by kind, by first try or retry, and by outcome, as planned already;
    - the log entry `request.retried`, which is to give the number of failed tries and the wait too;
    - a new counter for the time spent in a strategy's waits. Waits that run side by side add up.
15. **A strategy can add what only it knows,** in the program's own log.

## Consequences

- **A circuit breaker is possible,** since a strategy hears of every try before it goes out and after it has ended. It sees the failures of all partitions of the hub, also of parts that Spruit fetches ahead.
- **When the pause of a simple circuit breaker ends, the requests that still wait can all go out together,** because Spruit does not ask again after a wait. One that lets a single request through first needs more code.
- **A strategy that only spaces retries has to answer zero for the first try.**
- **A method can be added to the interface later without breaking a program,** if it [has a body](https://learn.microsoft.com/dotnet/csharp/advanced-topics/interface-implementation/default-interface-methods-versions). In Rust, a new method needs a body too, and the trait must still work behind `dyn`.
- **A Rust closure has to name the type of its argument.**
- **Libraries that wrap a whole call do not fit,** such as Polly in .NET. One that only works out waits can be used inside a strategy.
- **The form was tried in small programs in both languages,** with Fibonacci waits, a circuit breaker and a strategy that hands requests on. Spruit was not part of them.

**Not settled here:**

- **All names,** those of the kinds of request and of failure too, and from which release on there are strategies.
- **Which strategies Spruit brings along beside its default,** if any, with which settings, such as the scale of Fibonacci waits, and whether a program can derive from them.
- **Whether a strategy is told the hub or the storage account.**
- **What `Ended` says in detail:** which answers count as `Answered` and which as `Failed`, what it says of a try that is interrupted after it went out, which values it gets, and whether it always comes before the next question for the same request.
- **The count of failed tries and the time so far:** whether they begin anew when a part that is fetched ahead becomes needed.
- **What the error says when a strategy gives up after one or more failed tries.**
- **What happens if a strategy answers with a wait below zero, or if one of its methods throws or panics.**
- **How a retry policy of the Azure SDK can be used** as a strategy.
- **How the tries for a token are counted and labelled** beside those of the request that needs it, in the metrics too.
- **When exactly `request.retried` is written,** also for a wait that is broken off, and whether its wait is the one that was asked for or the one that passed.

## Alternatives considered

- **An abstract class in .NET,** as in Azure's libraries. It can grow in the same way. But a strategy could not have another base class.
- **A function.** It is the shortest form for Fibonacci waits, and a Rust closure still gives it. But a circuit breaker would need two functions that share a state.
- **To ask only after a failure,** as Azure's Event Hubs library for .NET does. A circuit breaker could then not hold back a first try.
- **To ask again after each wait, until the answer is zero.** A circuit breaker could then let one request through and keep the others waiting. But a strategy that only spaces retries would give its wait again, and never get to send.
- **One strategy for all remotes.** It would have to keep the remotes apart itself.
- **A table of settings,** with a strategy for each kind of request and a default for the rest. It would need more names, and rules on which entry wins. It can be added later.
- **To leave the reports to the strategy.** One that forgets them would hide an outage.
