# 0147. Ending a batch that is over does nothing

> *A program can end a batch that is already over at any time, and nothing happens. By record 0140, the call threw if another call was running on the same object.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0140](0140-envelopes-counts-the-events-that-it-writes.md) (point 7, for ending a batch that is already over: that each call takes the object, and that one of two calls at the same moment throws)
- **Issue:** none

## Context

By 0140, point 7, one of two calls on the counting object at the same moment throws. The one exception is a call that ends a batch during its own send. In .NET, the end of a `using` block ends a batch, also one that is over already. If a program leaves that block while its next batch is being sent, `Dispose` throws, and can hide the error with which the program was leaving. Our guide for .NET says that `Dispose` doesn't throw.

## Decision

**A call that ends a batch does nothing if the batch is over,** also while another call on the object runs. A batch is over when it was ended, when its send has finished in any way, or when the program's function failed while an event was being added. For a batch that isn't over, 0140 holds as it is.

## Consequences

- The call looks only at its own batch. Once a batch is over, it stays so. So the call needs no turn on the object, and can't disturb the call that is running.
- A program that uses the object from two threads at the same moment doesn't learn of that from this call.
- Only .NET has the case. In Rust, the compiler allows no second batch while the first can still be used or ended.

## Alternatives considered

- **The call throws, as before.** It would show a mistake in the program, but at a place where the exception can hide another one.
