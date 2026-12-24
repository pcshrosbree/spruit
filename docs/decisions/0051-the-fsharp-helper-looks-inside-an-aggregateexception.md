# 0051. The F# helper looks inside an `AggregateException`

> *An `AggregateException` with exactly one exception inside is replaced by that one, again and again until nothing changes. In F#, the helper that returns a `Result` does this before it decides whether a failure is one it knows. Nothing else in the package does it.*

- **Status:** Accepted
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** none; it relates to [#27](https://github.com/pcshrosbree/spruit/issues/27)

## Context

[Decision 0049](0049-errors-in-the-fsharp-package.md) plans one helper for the F# package, which is not built yet. It runs a program's handler over a stream and returns a `Result`. The decision left open whether that helper looks inside an `AggregateException`.

The question comes up because of the TaskSeq library. Some of its functions, such as `TaskSeq.map`, wrap an exception that comes after a wait, and each of these adds a layer. One that is raised at once is not wrapped. The wrapping happens in the program's own code, after the reader has raised its error. So the package can undo it only in code that stands after those
functions, as the helper does.

**What a trial showed,** with a simulated stream:

- **After `choose`, `filter` and `map` in a row,** an `IOException` arrived inside three layers, and so did a cancellation. Taking off one layer left two.
- **Five versions of `FSharp.Control.TaskSeq` wrap in the same way:** 0.3.0, 0.4.0, 0.6.0, 1.0.0 and 1.1.1. The other published versions were not tried.
- **.NET has the repeated rule built in.** [`AggregateException.GetBaseException()`](https://learn.microsoft.com/dotnet/api/system.aggregateexception.getbaseexception) goes through every layer that holds exactly one exception.

## Decision

1. **The rule:** an `AggregateException` that holds exactly one exception is replaced by that one, and the rule is applied again to the result. One that holds several exceptions stays as it is, and so does an empty one, which .NET allows.
2. **The helper applies it** to any exception that comes from asking the stream for its next item (`MoveNextAsync`), with or without a wait, before it looks whether it knows the failure. It does not apply it to an exception of the handler.
3. **It calls `GetBaseException()`, and only on an `AggregateException`.** On another exception, the method of that name returns the innermost cause, which is not wanted here.
4. **What comes out** is decided by the exception at which the rule stops:
   - If the helper knows that failure, it returns an `Error` that holds that exception.
   - If it is a cancellation, the helper raises it as itself.
   - Any other failure is raised without the layers that the rule took off, so a program can catch it by its own type.
5. **The helper raises an exception that was inside another with `ExceptionDispatchInfo`,** which keeps the stack trace of the place where it was first raised.

This adds to decision 0049 and settles that open point. Its six points do not change.

## Consequences

- **A program that uses the helper need not know about the wrapping.** A failure of the reader gives the same answer with and without `TaskSeq.map` in between.
- **The helper can take a program's own exception for the reader's.** If the program's code in the stream raises an `AggregateException` around one `IOException`, that one can look like a lost connection. Decision 0049 names the same doubt for a plain `IOException`, and how the package recognises a lost
  connection is still open there.
- **The stack traces of the outer exceptions are lost.** In the trial, only they named the TaskSeq functions.
- **If TaskSeq stops wrapping,** the rule can stay. An exception without layers is left as it is. An `AggregateException` around one exception that reaches the helper through `MoveNextAsync` still loses its layer, whoever raised it.
- **A program with its own loop still gets the `AggregateException`,** if a function such as `TaskSeq.map` has wrapped a failure or a cancellation. The package's documentation is to show two things it can do:
  - **Use .NET's own `Select` and `Where`** in place of `TaskSeq.map` and `TaskSeq.filter`. In the trial they passed the reader's exception on as it was. `Select` did not take off layers that were there already.
  - **Apply the rule where it catches.** This runs inside a `task { … }`, where `items` is the stream and `save` is the program's own. The condition recognises a wrapped `IOException`. It does not tell whether the reader or `save` raised it, and a wrapped cancellation still leaves the loop wrapped:

    ```fsharp
    let unwrap (e: exn) = match e with :? AggregateException as a -> a.GetBaseException() | _ -> e

    try
        for item in items do
            do! save item
    with e when (unwrap e :? IOException) ->
        report e
    ```

- **The helper's tests need failures and cancellations that come after a wait,** behind one such function and behind several.

## Alternatives considered

- **Leave the wrapping alone, and describe it.** A failure that the helper knows would then come out as an exception and not as an `Error`, once `TaskSeq.map` has wrapped it after a wait.
- **Apply the rule once.** Two functions in a row are enough to defeat it.
- **Leave the layers on a failure that the helper does not know.** That keeps the trace through the TaskSeq functions. But a program could then not catch the failure by its own type, and the rule would have an exception.
- **Offer also a function that a program puts last, before its own loop.** It does more than the condition above: a cancellation comes out as itself, and the loop's own code is left alone. But nothing in it is special to Spruit. It is one more public function to document and test, and nothing warns
  a program that puts it in the wrong place. It can still come later without breaking a program.
