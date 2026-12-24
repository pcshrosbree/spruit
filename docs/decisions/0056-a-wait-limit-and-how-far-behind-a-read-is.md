# 0056. A wait limit, and how far behind a read is

> *A program can get control back when no item has come for a time that it sets, and then go on with the same read. Nothing is lost or repeated by that. In .NET, Spruit offers it, because the obvious way to write it by hand breaks the stream. In Rust, the usual `timeout` around the next item does it, and Spruit promises that this is safe. A program can also ask a read for the newest event of its partition, as the reader last heard of it.*

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#109](https://github.com/pcshrosbree/spruit/issues/109), only its point on a heartbeat that says "still waiting"

## Context

A read of a hub has no end. When it has caught up, the program waits for the next item, perhaps for hours. Some programs have something to do in the meantime, such as writing out a half-full batch, saving a checkpoint, or reporting that they are alive.

Microsoft's clients have an option for that, and one of them also tells how far behind the reader is. Their source, at [.NET 5.12.2](https://github.com/Azure/azure-sdk-for-net/blob/11598634ace84b3bfdbed33231cf048dac70eb8b/sdk/eventhub/Azure.Messaging.EventHubs/src/Consumer/ReadEventOptions.cs) and [Rust 0.17.1](https://github.com/Azure/azure-sdk-for-rust/blob/8a953ef10fe9b0fd8815dddcfefd813f4612d76f/sdk/eventhubs/azure_messaging_eventhubs/src/consumer/mod.rs), shows this:

| | .NET | Rust |
| --- | --- | --- |
| Nothing comes for a set time | `MaximumWaitTime`: the loop gets an empty event, and the read goes on | `receive_timeout`: the stream yields [an error](https://github.com/Azure/azure-sdk-for-rust/blob/8a953ef10fe9b0fd8815dddcfefd813f4612d76f/sdk/eventhubs/azure_messaging_eventhubs/src/common/recoverable/receiver.rs), and ends |
| The partition's newest event | `TrackLastEnqueuedEventProperties`, on by default: it comes along with the events | No option for it. A program can ask the hub with a separate call |

**In .NET, a program cannot easily add this from outside.** An `IAsyncEnumerator` takes one request at a time. For a stream written as an async iterator, the C# specification says that the result of calling `MoveNextAsync` while the last call is still running [is unspecified](https://learn.microsoft.com/dotnet/csharp/language-reference/language-specification/classes#151652-advance-the-enumerator), and says the same of [`DisposeAsync`](https://learn.microsoft.com/dotnet/csharp/language-reference/language-specification/classes#151654-dispose-of-resources). But that is what a program does if it gives up a wait with `WaitAsync` and then asks again.

**A small trial shows what can happen.** A stream gave 200 numbers at uneven times, and the program gave up each wait after 2 ms, except in the case with the token, which was cancelled once, after 20 ms. It ran on .NET 10.0.16 with an async iterator, and on tokio. A hand-written .NET enumerator was not tried, and can behave differently.

| How the program gives up | Result |
| --- | --- |
| .NET: keep the pending request, and wait for the same one again | All 200, in order |
| .NET: `WaitAsync`, then `MoveNextAsync` again | In two runs 8 and 7 numbers, the last of them 3 both times, and then an `InvalidOperationException`. In the first run an unhandled exception also ended the process |
| .NET: cancel the token | 6 numbers, then the cancellation. After that the stream is finished |
| Rust: `tokio::time::timeout` around `Stream::next` | All 200, in order |
| Rust: the same around an `async fn` that takes a number and then waits | 94 of 200. The others were lost |

So .NET needs help from Spruit. In Rust the program can do it alone, but only if the stream keeps what it has taken when a wait is dropped.

## Decision

### The wait limit

1. **In .NET, a program can set a wait limit on a read.** If no item has come when it has passed, the program gets a *time-out* in place of an item: a value, and no exception. The read goes on. Without a limit, nothing changes.
2. **Spruit keeps the pending request** and answers the program's next one with it. So no item is lost, repeated or moved by a time-out, however short the limit is. A time-out is given only while the request is still pending. Once it has its answer, the program gets that: an item, the read's error or the cancellation.
3. **In Rust, Spruit promises that a dropped wait loses nothing.** A program may drop the future of the next item at any point, and ask the stream again. The stream keeps what it has taken and how far it has got, and goes on from there: no item and no error is lost, and no gap is reported twice. The public documentation says so, for every stream that Spruit returns. There is no wait limit of Spruit's own, since a program can put `tokio::time::timeout` around the next item.
4. **A time-out is no stream item.** It depends on the clock, so it has no place in the specification's item stream or in the golden data. Take the time-outs away, and what is left is a possible stream of the same read without a limit. The program gets a type of its own that is either an item or a time-out, and the four kinds of item stay four.
5. **A time-out says only that no item came.** The partition may be quiet. But the reader may also be opening a file, connecting again, or checking a position, and a group may be holding events back. It is no sign that the reader has caught up, and no gap.
6. **The limit counts from when the program asks.** The time in which it handles an item or a time-out does not count. In .NET, a limit that is not more than zero is refused as a mistake in the program.
7. **For the merge, a request stands until it is answered,** in both languages: a time-out or a dropped wait does not end it. So a group that carries on goes on measuring while the program handles a time-out ([MERGE-20](../../spec/merge.md#stall-policy)). A Rust stream cannot tell a dropped wait from a long one, so no other rule could be the same in both.
8. **It works for a partition, for a group, and for a [read of the events alone](0050-an-events-read-beside-the-combined-one.md).** With the events alone, the limit is for the next batch: a gap, or an item that is left out, does not start it again. The function for gaps starts only during a call for the next batch, and never while the program handles a time-out: a gap that comes then keeps its place and waits for the next call. In .NET, a function that is running is finished first, and point 2 applies before another one starts. In Rust, a `timeout` acts only when the stream gives control back, and by then it may have run several functions.
9. **In .NET, leaving the loop stops the read, also after a time-out.** Spruit tells the pending request to stop, waits until it has, and only then disposes the enumerator. So it does not wait for an item that may never come. Cancelling works as without a limit. In Rust, dropping the stream stops the read, as before.

### How far behind a read is

10. **A program can ask a read for the partition's newest event, as the reader last heard of it:** its sequence number, its enqueued time, and when the reader heard it. For a group, it asks for one partition. The answer comes at once, also during a wait. It is empty if the reader has heard nothing.
11. **Asking never sends a request.** It returns what the reader knows from its own work, from which the gauge `spruit.lag.sequence` is made too. A files-only read that may not ask the hub knows nothing here.
12. **It is a hint.** It can be old, and it can even be earlier than the last event delivered. The distance between two sequence numbers is no count of events ([decision 0028](0028-what-sequence-numbers-may-be-used-for.md)). A program that has reached the event named here has reached what the reader last heard, and not the partition's end.

## Consequences

- **A program can use a time-out to save its checkpoint:** that of the last batch up to which it has handled everything. The time-out itself moves no checkpoint.
- **The obvious mistake in .NET is still possible** for a program that calls the enumerator by hand and sets no limit. The documentation of the read warns of it.
- **A limit can be too short to be useful, but never too short to be safe.** A time-out undoes none of the work behind the request.
- **The promise for Rust binds every part of the reader.** What has been taken from a channel, a file or a link has to be kept in the stream and not in the future that waits for it. The first code that returns a stream comes with a test that drops the future at each point where it can wait, and then compares the items, the calls of the function for gaps and the error at the end ([what gets past the checks](../contributing/rust.md#what-gets-past-the-checks)).
- **The .NET tests need both ends:** a limit that passes again and again while items, gaps and an error come, and a loop that is left or cancelled during a pending request on a partition where nothing comes.
- **The two languages differ in form and not in what can be done.** The items are the same.
- **The heartbeat of [#109](https://github.com/pcshrosbree/spruit/issues/109) is not one of its notices.** A time-out reports nothing about the reader. The rest of #109 stays open.
- **The [API sketch](../design/api.md#if-you-know-microsofts-clients) gets a table** for people who come from one of Microsoft's clients: each option, and what takes its place.

**Not settled here:**

- **All names,** and where the calls are.
- **Whether a Spruit stream in .NET refuses a second request** while one is pending, with an exception and without harm to the first. To settle with the first code that returns a stream.
- **How the reader learns of the newest event,** and how often. Decision 0053, point 10, leaves that open too.

## Alternatives considered

- **An empty event or an empty batch,** as in Microsoft's .NET client. Every handler would have to test for it, and one that forgets reads fields of nothing. It would also be an item that depends on the clock.
- **A fifth kind of item.** The two languages, or two runs, would then give different streams from the same input.
- **An error that ends the read,** as in Microsoft's Rust client. A quiet partition is no failure, and the program would have to start again from its checkpoint each time.
- **Only an example in the documentation, for .NET.** Correct code by hand has to keep the pending request, use it only once, and end it before the enumerator is released. That is too easy to get wrong for something that many programs need.
- **A wait limit in Rust as well.** It would do what one line does today.
- **The newest event as part of each batch.** It would make the same events look different from one run to the next.
- **No value for the newest event, since the gauges have it.** A program would have to listen to its own metrics to act on it.
