# 0088. Retry policies of the Azure SDK can be plugged in

> *A program that already has a retry policy for the Azure SDK can use it with Spruit, through a small bridge. In .NET that holds for the waits and settings of Azure.Core, and later for a policy written for Event Hubs. In Rust it holds for a policy written for `azure_core`. Azure.Core's own class `RetryPolicy` cannot be used, because it runs only inside Azure's pipeline.*

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Adds to:** [0086](0086-a-program-can-bring-its-own-retry-strategy.md), which left this open
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106)

## Context

A program can bring its own retry strategy ([decision 0086](0086-a-program-can-bring-its-own-retry-strategy.md)). Many programs that read from Event Hubs already have a retry policy for the Azure SDK, and should not have to write it again.

What can be asked from outside was read in Azure's source and tried with the released packages: `Azure.Core` 1.60.0, `Azure.Messaging.EventHubs` 5.12.2 and `azure_core` 1.1.0. Nothing was sent over a network.

| Azure's type | Can Spruit ask it? |
| --- | --- |
| .NET, [`DelayStrategy`](https://github.com/Azure/azure-sdk-for-net/blob/11598634ace84b3bfdbed33231cf048dac70eb8b/sdk/core/Azure.Core/src/DelayStrategy.cs): the waits | Yes. It does not know when to stop |
| .NET, [`RetryOptions`](https://github.com/Azure/azure-sdk-for-net/blob/11598634ace84b3bfdbed33231cf048dac70eb8b/sdk/core/Azure.Core/src/RetryOptions.cs): the settings of a client | Yes: the number of retries, the mode and the delays |
| .NET, [`RetryPolicy`](https://github.com/Azure/azure-sdk-for-net/blob/11598634ace84b3bfdbed33231cf048dac70eb8b/sdk/core/Azure.Core/src/Pipeline/RetryPolicy.cs) of `Azure.Core` | No. It works only as a step of a pipeline: it sends and waits itself, and gives out neither its waits nor its number of retries |
| .NET, [`EventHubsRetryPolicy`](https://github.com/Azure/azure-sdk-for-net/blob/11598634ace84b3bfdbed33231cf048dac70eb8b/sdk/eventhub/Azure.Messaging.EventHubs/src/EventHubsRetryPolicy.cs), written by the program | Yes. It is asked with the last exception |
| .NET, `EventHubsRetryOptions`: the settings of an Event Hubs client | Only in part. A policy of the program's own in `CustomRetryPolicy` can be taken out and given to the bridge. The calculation from the other settings is not public |
| Rust, the trait [`RetryPolicy`](https://github.com/Azure/azure-sdk-for-rust/blob/8a953ef10fe9b0fd8815dddcfefd813f4612d76f/sdk/core/typespec_client_core/src/http/policies/retry/mod.rs) of `azure_core`, implemented by the program | Yes, if the program still has it. A client's `RetryOptions` does not give it back |

All names of Spruit in this record are placeholders.

## Decision

### The bridges

1. **For storage in .NET, a bridge in `Spruit.EventHubs`** makes a strategy from a `DelayStrategy` with the greatest number of retries, or from the `RetryOptions` of a client. That package takes `Azure.Core` already ([decision 0059](0059-a-hubs-settings-are-plain-data.md), point 9), so nobody gets a new dependency. It comes with the reads from storage.

   ```csharp
   storageRetry: RetryStrategy.FromAzure(myDelayStrategy, maxRetries: 5)
   storageRetry: RetryStrategy.FromAzure(myBlobClientOptions.Retry)
   ```

2. **For the live hub in .NET, a package of its own** makes a strategy from an `EventHubsRetryPolicy`. It brings `Azure.Messaging.EventHubs` along, and only programs that want the bridge get that. Work on it begins with the live reader, and not before. The proposed name is `Spruit.EventHubs.AzureSdk`.

   ```csharp
   liveRetry: AzureSdkRetry.From(myEventHubsRetryPolicy)
   ```

3. **For storage in Rust, a bridge in `spruit-eventhubs`** makes a strategy from an `Arc<P>`, where `P` implements `azure_core`'s `RetryPolicy`. A program can give the same policy to Azure and Spruit: it keeps the `Arc<P>` and gives each a clone of it. For Azure, `P` has to be a concrete type that lives for `'static`. That crate takes `azure_core` already. It comes with the reads from storage.

   ```rust
   .storage_retry(FromAzure(Arc::clone(&my_policy)))
   ```

### What every bridge does

4. **It is a strategy like any other, and Spruit calls it as decision 0086 says.** Before a first try it answers zero, without asking the policy. After a failure that Spruit may try again, it goes by point 7. It does nothing with `Ended`, so the policy is not told how each try ended. When the bridge asks an `EventHubsRetryPolicy` how long to wait, it gives it an exception that describes the last failure, and the number of failed tries.
5. **It gives the policy no answer of storage,** since that can hold secrets (decision 0072, point 11). If storage asks for a wait, the bridges for storage take the longer of that and the policy's own.
6. **All else is as decision 0086 has it.** Spruit decides which failures allow another try, how long one try may take and what the limit is. It does the waiting, and reports every retry. The policy can say no to another try. It is called from several threads at once, and has to answer promptly.

7. **It counts as Azure's own clients do.** After `n` failed tries, a `DelayStrategy` is asked with `GetNextDelay(null, n)`, unless `n` is greater than the number of retries. An `EventHubsRetryPolicy` is asked with `CalculateRetryDelay(exception, n)`. In Rust, the policy is first asked `is_expired`, with the time so far and `n - 1`, and if it is not, `sleep_duration(n)`. If `sleep_duration` returns a negative duration, the bridge uses zero for the policy's wait.

### What has no effect

8. **From `RetryOptions`,** the `NetworkTimeout`.
9. **From an `EventHubsRetryPolicy`,** the time that it allows for one try.
10. **From a `RetryPolicy` in Rust,** what it says about headers and status codes, and a way of waiting of its own. The bridge asks it only whether to stop and how long to wait.

## Consequences

- **A class derived from Azure.Core's `RetryPolicy` cannot be given to Spruit.** If the program still has the `DelayStrategy` and the number of retries that it made the policy with, it gives those. Otherwise it writes its waits anew as a strategy.
- **If a client has such a policy set, it ignores its `Retry` settings.** The bridge from `RetryOptions` cannot see that, and then takes settings that are not in use. The documentation says so.
- **A circuit breaker needs Spruit's own interface,** by point 4.
- **A `DelayStrategy` that looks at the answer gets none.** One that normally waits longer after HTTP 429, for example, receives `null`, so it cannot recognise the 429. The bridge still honours a longer wait that storage asks for.
- **A policy for Event Hubs can answer differently than in Azure's client,** if it tells failures apart. Spruit has only its own account of a failure, and the bridge makes an exception from that. Azure's default policy for Event Hubs, for example, allows another try after a `TimeoutException` but refuses one after a plain `Exception`.
- **A policy in Rust that looks at the time can stop sooner than in Azure's client.** Spruit's time so far has the first try in it, and Azure's clock starts after that. If the first try takes long, the policy can refuse even the first retry.
- **There is one more package to publish and keep,** once the live reader is there.

**Not settled here:**

- **The name of the package,** and all other names.
- **Which failure becomes which exception** in the bridge for Event Hubs, and what that bridge does if the hub asks for a wait.
- **A bridge from Rust's settings for Event Hubs.** Azure's library has four of them and no policy of the program's own. This waits for the live reader.
- **The details of the bridge from `RetryOptions`:** whether it copies the settings when it is made or sees later changes, whether its waits have Azure's random part, and what a `MaxDelay` does beside a fixed delay.

## Alternatives considered

- **For Rust: to take the policy itself, and not an `Arc`.** A program that uses the policy only with Spruit could pass it directly. But a program that shares it with Azure already has an `Arc<P>`, and `azure_core` does not implement `RetryPolicy` for `Arc<P>`.
- **No bridges, but a sample in the documentation.** It is a class of about ten lines for the waits. But everybody would copy it, and each would have to get the first try and storage's own wait right.
- **To hand Azure.Core's whole `RetryPolicy` to the storage library.** It would retry inside one of Spruit's tries. Spruit could no longer decide on each retry, and one budget for a download that breaks off would need new work, and so would the report of every retry.
- **A bridge from `EventHubsRetryOptions` too.** Spruit would have to write Azure's calculation again, with its random part and its extra wait when the hub is busy, and to follow it when Azure changes it.
- **The bridge for Event Hubs in `Spruit.EventHubs`.** Every program would get Azure's Event Hubs client with it.
- **Bridges from Azure's ready-made settings in Rust,** `ExponentialRetryOptions` and `FixedRetryOptions`. A program can keep those settings and give them to Spruit too. But Azure's calculation from them is not public, so Spruit would have to write it again, and to follow it when Azure changes it.
