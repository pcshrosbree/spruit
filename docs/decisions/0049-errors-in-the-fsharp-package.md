# 0049. Errors in the F# package

> *In F#, a stream that fails raises the same exception as in C#. One helper runs a program's handler over a stream and returns a `Result`, and a call that gives a single answer returns a `Result` too. A stream that carried its error as an item could hide a
> failed read. The new F# names and the list of error cases are still open.*

- **Status:** Accepted
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** none; it relates to [#27](https://github.com/pcshrosbree/spruit/issues/27)

## Context

[Decision 0015](0015-fsharp-package-priorities.md) plans an F# package on top of the C# library, with a union for the stream's items. It says nothing about errors. F# programs often use `Result` and `option` where C# uses exceptions and `null`.

**The errors meant here** are failures of the data or the service that stop a read, such as a damaged Capture file or a lost connection. A wrong argument is a mistake in the program and stays an exception.

**What is already settled:**

- A partition's stream has no end of its own. It goes on until it fails or the program cancels it, the error is not an item, and in .NET the enumerator throws ([ITEM-21](../../spec/stream-items.md#what-is-not-an-item)). A group's stream is the same
  ([MERGE-17](../../spec/merge.md#items-of-the-merged-stream)).
- A Capture file in memory can be read with a plain call or as a stream, which ends without an error when the file ends ([decision 0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)). Both deliver every block before a faulty one, and nothing of that one
  ([decision 0041](0041-nothing-of-a-faulty-block-is-delivered.md)).
- A Capture file that Spruit refuses gives a `CaptureFormatException` ([decision 0043](0043-the-public-error-for-a-refused-capture-file.md)).

**What a trial showed.** Small F# programs read a simulated stream that fails after three events:

- **With the error as a last item,** a program that picked out the events and counted them reported "3 events" and ended normally. A second one, whose `match` had `_ -> ()` for the other cases, ended normally and said nothing. Neither drew a compiler warning.
- **With the exception,** the program that counted events stopped with an exception. If the failure came after a wait, that was not the reader's own but an `AggregateException` around it, for the reason given under [Consequences](#consequences).

## Decision

1. **A stream raises the C# exception.** It has the same items as in C# and ends in the same way.
2. **One helper runs a program's handler over a stream and returns a `Result`.** It waits for the handler to finish with an item before it asks for the next. After each item the handler says whether to go on or to stop. A program can use the helper or write its own loop.
3. **What the helper returns:**
   - **`Ok`** means that the handler stopped the read, or that the stream came to an end without an error, as a file's does.
   - **`Error`** holds a case of a union, with the C# exception inside. The helper makes one from a failure that it recognises, raised while it waits for the next item.
   - **Any other failure there still comes out as an exception,** and so does an exception of the handler.
4. **A cancellation is never an `Error`.** It raises `OperationCanceledException`, as in C#.
5. **A call that gives a single answer returns a `Result`,** with the same rules for what is an `Error`. One that collects a whole file's events into one answer would give all of them, or an `Error` and none. It would stand beside the two reads of decision 0039, which do
   not change.
6. **What can be absent is an `option` or a `voption`, never `null`,** in the package's own types. `voption` is for the fields of an event, since it needs no allocation for each event; `option` is for what comes rarely, such as the bounds of a gap. The C# exceptions
   keep members that can be `null`, and the package offers those values as an `option`.

This adds to decision 0015 and changes nothing in it. The specification does not change.

## Consequences

- **A program with its own loop gets an exception when the read fails,** unless it catches and drops it. A program that uses the helper or a single call can still overlook a failure, by ignoring the `Error`.
- **`Ok` does not prove that nothing was wrong.** A gap can come just before an error, even one that a group has already received. A program that stops at that gap never sees the error. Its own loop would not see it either.
- **The helper keeps the handler's exceptions apart from the reader's, and no more.** If a program puts its own code into the stream, such as a function that maps the items, an exception from that code can reach the helper while it waits for the
  next item. An `IOException` alone cannot tell the helper whether the reader or that code failed.
- **Functions of the TaskSeq library can change an exception's type.** In a trial in December 2026 with `FSharp.Control.TaskSeq` 1.1.1, a stream went through `TaskSeq.map`, `TaskSeq.choose`, `TaskSeq.filter` or a `taskSeq { for … }`. A failure or a cancellation that came after a
  wait then arrived as an `AggregateException`, with the original inside. No failure was silent. But a catch of `IOException`, `CaptureFormatException` or `OperationCanceledException` did not match. The trial's helper, which did not look inside, raised the `AggregateException` too: a
  failure gave no `Error`, and a cancellation did not come out as itself. `TaskSeq.takeWhile` and .NET's own `Select` passed the original on.

  **Points 1 and 4 hold for what the package itself raises.** So its own streams are not built with a `taskSeq { for … }` over another stream, which would break both. A program can still read a stream inside `taskSeq`, as decision 0015 plans, and has to expect the `AggregateException` there.
- **A program that wants to end quietly at shutdown** catches the cancellation itself, and should do so only when its own token was cancelled. With one of those functions in between, that catch can miss it. A handler that is running has to watch the token itself.
- **The `Error` holds an exception.** [Microsoft's F# guide](https://learn.microsoft.com/dotnet/fsharp/style-guide/conventions#error-management) warns against returning the exception itself as the error, which leaves the caller to find out what it means. Here the union's case says
  what failed, and the exception inside keeps the details without a copy. A new kind of damage in a Capture file then fits the case that is there.
- **More to keep than with exceptions alone:** the union, what a handler answers, and how the helper treats cancellation and clean-up.

## Still open

- **All new names in F#,** those of the helper, the union, its cases and the handler's two answers included.
- **The list of cases.** It depends on which failures end a read, some of which are open in [#27](https://github.com/pcshrosbree/spruit/issues/27), and on the public exceptions, of which only the one for a refused Capture file is settled.
- **How the package recognises a lost connection.** An `IOException` alone does not show one.
- **Whether the helper looks inside an `AggregateException`.** A second helper in the trial did, as long as each held one exception. It returned the `Error`, and raised a cancellation as itself. It had to look through three layers after `choose`, `filter` and `map` in a row. It also took a program's
  own wrapped `IOException` for the reader's.
- **What a program sees when opening or closing the stream fails,** also when something else has failed already.
- **What the plain read of a file in memory looks like in F#,** and whether there is a call that collects a whole file.
- **When a case may be added to the union.** Adding a case can give callers an incomplete-match warning when they recompile, if they matched the old cases one by one without a wildcard.

## When to look again

- **When #27 and the public exceptions are settled:** choose the cases, before the package is first released.
- **If the public exceptions let a program tell the reader's failures from its own by type:** the helper may then have less to do.
- **If the helper turns out hard to keep simple when it is built:** the exceptions alone are a sound start, and the helper may come after them.

## Alternatives considered

### The error as the stream's last item

It is the form nearest to `Result`, and a `match` that leaves the case out, with no wildcard, gets a compiler warning. But to pick out the events of a stream is ordinary F#, and it hides the failed read, as the trial showed. It would also need a stream that differs from the
specified one, or a change to [decision 0008](0008-pull-based-primary-api.md) and ITEM-21.

### The C# exceptions alone

This is a sound start, and most of the safety chosen here comes from it. A careful program can do by hand what the helper does. The helper was chosen for convenience:

- In the trial, a program's simple loop took an `IOException` of its own handler for the reader's, and the helper did not.
- The compiler checks that a `match` covers the union's cases.
- A handler can deal with an item and then stop.

Expected failures are also values under [the project's F# rules](../contributing/dotnet.md#errors-and-nulls).

### Both forms of every reading function

It contains the first alternative, with its fault, and doubles what has to be documented and tested. [Npgsql.FSharp](https://github.com/Zaid-Ajaj/Npgsql.FSharp/issues/80) shows a related risk. It had functions of the same name in two namespaces, one returning a `Result` and the
other raising. A user pointed out that the same line could drop an error with one and not with the other.

## References

- [Decision 0015](0015-fsharp-package-priorities.md): what the F# package offers, in order of value.
- [When a read fails](../design/api.md#when-a-read-fails): the same question for C# and Rust.
