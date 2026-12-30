# 0158. How a send in .NET tells a program what became of its events

> *A program lets the counting object call its own function to send a batch. Afterwards, the call gives a value if the events are confirmed or if there was nothing to send. If nobody knows, it throws an exception of its own, with the program's exception inside. So a cancellation that leaves the call always means that nothing went out.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Issue:** none

## Context

By [record 0140](0140-envelopes-counts-the-events-that-it-writes.md), points 2 and 7, a send has three ends: nothing went out, *confirmed* and *not known*. After each, the program does something else. If nothing went out, it can send the same events again. If the end is *not known*, the hub can have them already.

In .NET, two of these ends can look alike:

- **A cancellation** is the same exception, `OperationCanceledException`, whether it comes before the program's function is called or out of that function. The first means that nothing went out, the second that nobody knows.
- **A batch that is ended while its send is running** is *not known*, also if the send then ends well. Then there is no exception at all, and the program would take the end for *confirmed*.

Our [guide for .NET](../contributing/dotnet.md#exceptions-that-consumers-see) says that an error never holds a secret or an event's contents, "even in an error it wraps". What the program's own function throws can hold either, and Spruit can't know.

## Decision

1. **If the end is *not known*, the call throws `SendOutcomeUnknownException`.** Its inner exception is the very object that came out of the program's function. There is none if the function threw nothing: the batch was ended first, or the function gave no task. The message says nothing of the inner exception and nothing of the events, and Spruit logs neither.
2. **A cancellation that leaves the call always means that nothing went out.** One that the program's function reports is the inner exception of point 1.
3. **Otherwise the call gives a `SendOutcome`:** `NothingSent` or `Confirmed`. They stand in this order, so that a value that nobody has set never says *confirmed*. *Not known* isn't among them, since no call ever gives it.
4. **The call that ends a run follows the same rules.**
5. **The guide for .NET gets one exception:** an exception that the program's own function threw may be the inner one. It is the program's, and Spruit says nothing of what is in it. This holds for nothing else, such as what a credential or the hub gave.

The documentation of both calls says that a program takes every exception that isn't named there for *not known*. If memory runs out, one can come out that isn't wrapped.

## Consequences

- A program that catches the exceptions of its own client, such as Microsoft's `EventHubsException`, finds them one level down.
- .NET prints an inner exception together with the outer one. So a program that logs Spruit's exception also logs the text of its own.
- In Rust, neither of the two ends looks like another one: a program cancels by dropping the future, and then nobody waits for an answer. The form there comes with Rust's part.

## Alternatives considered

- **The program's exception comes out as it is, and a property of the batch says the end.** Nothing would be wrapped. But a program that doesn't know of the property takes one cancellation for the other. The closing event has no batch, so it would need a second place.
- **The call never throws for a send that failed, and gives a result.** A program that doesn't look at it loses events without a sign.
- **An exception of our own without the inner one.** The guide could stay as it is. But a program that doesn't write its own exception down inside its function would never learn why the send failed.
- **A yes or no in place of `SendOutcome`.** In .NET, a send that gives `false` reads as if it had failed.
- **`SendNotConfirmedException` as the name.** If a batch is ended too early and its send then ends well, the hub has confirmed the events, and the name would say something false.
