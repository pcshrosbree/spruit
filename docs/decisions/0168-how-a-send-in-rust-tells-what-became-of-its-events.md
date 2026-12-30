# 0168. How a send in Rust tells a program what became of its events

> *A send gives a value if the events are confirmed or if there was nothing to send. If nobody knows, it gives an error of Spruit's own, with the program's error inside. So a program that passes errors on with `?` still learns whether something may have gone out.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Issue:** none

## Context

By [the page on counting](../../spec/counting.md), COUNT-6, a program that waits for a send learns which of three ends it was: nothing went out, *confirmed* or *not known*. [Record 0158](0158-how-a-send-in-dotnet-tells-what-became-of-its-events.md) has the form for .NET, and left that for Rust to Rust's part.

In Rust, a program cancels by dropping the future, and then nobody waits for an answer. So the two ends that look alike in .NET don't here. But two others do:

- **A program passes errors on with `?`.** One function makes the client's batch and then sends it, and both can fail with the same error of the client. In the first case nothing went out, in the second nobody knows. Further up, they would be one error.
- **Since [record 0167](0167-where-rust-takes-the-name-of-a-run.md), a call can fail because there is no name for a new run.** Then nothing went out.

Our [guide for Rust](../contributing/rust.md#types-derives-and-errors) says that no error keeps one from below that may hold a secret or an event's contents. What the program's own function gives can hold either, and Spruit can't know.

## Decision

1. **`send` gives `Result<SendOutcome, NotKnown>`.** `SendOutcome` is `NothingSent` or `Confirmed`. `NotKnown` has the program's error inside, and always means that the function was called.
2. **`begin_batch` gives a `Result`.** The name of a new run is drawn there. If there is none, no event has been made yet, and nothing has changed.
3. **`end_run` gives `Result<SendOutcome, EndRunError>`.** This error has two cases: no name for the run, so nothing went out; or *not known*.
4. **The program's error is kept as a `Box<dyn Error + Send + Sync>`.** `source` gives it. The message and the `Debug` text of Spruit's error say nothing of it.
5. **The guide for Rust gets one exception,** as the one for .NET has it: an error that the program's own function gave may be inside. It is the program's, and Spruit says nothing of what is in it. This holds for nothing else.
6. **A dropped future gives no answer.** Dropped before the function was called, nothing has changed. Dropped while the function is pending, the events are *not known*. The call can't tell the program which it was, so the documentation says to treat the events as *not known*. A panic in the function that sends has the same end, and goes on to the caller.
7. **`SendOutcome` is `#[must_use]`, and neither it nor `EndRunError` is `#[non_exhaustive]`.** So the compiler warns if a program passes over the outcome, and no end gets lost in an arm for "anything else".
8. **No example of Spruit's takes the program's error out of Spruit's.** That would lose the difference again.
9. **`add` gives `Added`, which is `InBatch` or `NoRoom`, and not a `bool`.** It is `#[must_use]`. An event that finds no room gets no number, so if a program passes over that answer, no reader can notice the loss. With a `bool`, `batch.add(…)?;` compiles without a warning.

The names of these types can still change until the first release.

## Consequences

- A program finds the error of its own client one level down, and asks for its type with `downcast_ref`.
- An error that can't go to another thread doesn't fit. The program has to turn it into another one first, for example into a text.
- A failed send takes memory for the box. A good one doesn't.
- A program whose `main` gives such an error back prints only its name. To show the cause, it goes through `source`.

## Alternatives considered

- **`send` gives the program's own error as it is.** Whoever looks at the result of `send` itself could tell all ends apart. After `?`, nobody can.
- **`send` gives `Result<(), E>`.** A batch without an event would look like a confirmed one.
- **`NotKnown<E>` with the type of the program's error.** It would keep the type. But if the program's function gives a `Box<dyn Error>` or a `String`, `?` doesn't compile. The program would then take its error out to get on, and lose just what this is for.
- **The first `add` draws the name.** `begin_batch` couldn't fail. But `add` would then have two kinds of error, of which one has nothing to do with the event.
- **`end_run` gives the program's own error, made from Spruit's.** Nothing would make that conversion keep the two ends apart.
- **No room is an error of `add`.** Then nobody could pass over it. But it comes with every full batch and is no mistake, and a program would have to take it out of the errors again each time.
