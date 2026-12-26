# 0082. More ways to read one Capture file: from an open stream, and asynchronously

> *In .NET, a program can also read a Capture file from an open stream, and it can read a path or a stream asynchronously. In Rust, it can read one from everything that implements `std::io::Read`; an asynchronous call for these is left out there on purpose. A stream only has to go forward, so a file inside a zip archive can be read without unpacking it first.*

- **Status:** Superseded in part by [0085](0085-how-long-spruit-waits-for-storage.md) and [0093](0093-more-exact-rules-for-waiting-and-trying-again.md)
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) (point 2, which reads have a plain call)
- **Adds to:** [0074](0074-the-plain-read-of-a-file-in-memory.md) and [0080](0080-a-capture-file-is-read-from-a-local-disk.md), which left further calls open
- **Issue:** [#30](https://github.com/pcshrosbree/spruit/issues/30)

## Context

[Decision 0080](0080-a-capture-file-is-read-from-a-local-disk.md) gives a program a plain call for a path. Two kinds of program are not served by it:

- One that must keep the caller's thread free while it waits for a disk, such as a server or a program with a window.
- One whose file is not a regular file on a disk, such as an entry of a zip archive.

Decision 0080 looked at streams that can seek and know their length. A closer look at the decoder shows that neither is needed: it reads a file from front to back and never goes back. The length helps with faults: some are found earlier with it, and a file that ends too early can be told from a damaged one.

## Decision

### The calls

1. **In .NET there are three more,** beside `ReadEvents` for bytes and `ReadEventsFromFile` for a path:

   | | Plain | Asynchronous |
   | --- | --- | --- |
   | A path | `ReadEventsFromFile(path)`, from decision 0080 | `ReadEventsFromFileAsync(path, cancellationToken)` |
   | An open `System.IO.Stream` | `ReadEventsFromStream(stream)` | `ReadEventsFromStreamAsync(stream, cancellationToken)` |

   The asynchronous ones give an `IAsyncEnumerable<EventHubsEvent>`. The token can be left out. A stream that is `null` is refused at the call.
2. **In Rust there is one more: `CaptureReader::new(reader)`,** for every `R: std::io::Read`. It reads the header and gives a `Result<CaptureReader<R>, ReadError>`. The `CaptureReader` is itself the iterator over the blocks.
3. **Rust has no asynchronous call for a path or a reader.** That is a choice. (The asynchronous read of a file in memory as stream items, from decision 0039, stays planned in both languages.)
   - *For a path,* tokio [runs ordinary blocking reads on other threads](https://docs.rs/tokio/latest/tokio/fs/index.html), as most systems offer no others. A program can do the same for the whole loop, with `spawn_blocking`.
   - *For a reader,* the standard library has no asynchronous trait. To take tokio's would tie this call to the versions of tokio that it fits, and another trait would need adapters. A program that has such a reader can wrap it in [`SyncIoBridge`](https://docs.rs/tokio-util/latest/tokio_util/io/struct.SyncIoBridge.html) of `tokio-util`, inside `spawn_blocking`.
4. **What comes out is that of decision 0074:** events in .NET, blocks in Rust, the same good events before a fault, one error, and then nothing more. The asynchronous calls give events too, and no stream items. A call that gives items can be added under a name of its own, such as `ReadItemsFromFileAsync`.

### A stream

In this part, *stream* also stands for Rust's reader.

5. **It only has to go forward, and it has to hold one Capture file and no more.** The file begins where the stream stands at the first step of the loop in .NET, and at `new` in Rust. It ends where the stream ends. An Avro file does not say where it ends, so Spruit takes everything that follows for further blocks. Mostly that gives an error, but not always. On a connection that stays open, the loop waits for more after the last event. A program that has several files in one stream gives Spruit a part of it that ends with the file.
6. **In .NET, Spruit uses the length if the stream gives it.** If `CanSeek` is true, Spruit asks for `Length` and `Position` at the first step. What lies between them is the file. If nothing does, or if the stream stands behind its end, the file is empty. Spruit never seeks. If one of the two throws a `NotSupportedException`, it reads on without a length, and every other exception comes out. In Rust, `Read` gives no length.
   - *With a length,* a stream that ends too early gives an I/O error, and decision 0080, point 6, on a file that changes holds here too: after a fault in the file, Spruit asks for `Length` once more and compares it with the first answer.
   - *Without one, events can be lost without an error.* If the bytes stop between two blocks, the file looks whole ([CAP-5](../../spec/capture-file.md#reading)). If they stop inside a block, it looks damaged. Some other faults are found by another check, and so have another name or place.
   - *In both cases,* nothing shows that the file had lost its end before the stream was opened, if it was lost between two blocks.
7. **How the stream hands out its bytes changes nothing.** If a read brings fewer bytes than the decoder needs for its next step, Spruit asks for the rest. A read that brings none is the end. Spruit can offer room for more bytes than it needs, but it never asks again only to fill that room, before it gives the events of a block that is there. A stream that itself waits until the room is full can still hold them back. In Rust, a read that fails with `ErrorKind::Interrupted` is tried again. Every other error ends the loop, `WouldBlock` too.
8. **In .NET the stream stays the program's.** Spruit never closes it, not after an error either. From the first step until the loop has ended or its enumerator is disposed, the program keeps the stream open and does not use it. After that, Spruit can have read further than the last event that came out. In Rust the `CaptureReader` owns what it gets, and drops it. A program that wants to keep its reader gives `&mut reader`, and it too can have been read further.
9. **In .NET, what a call for a stream returns can be looped over once.** The first loop that asks for an event has it, also if it then fails. Every further loop over it fails at its first step with an `InvalidOperationException`, also if two start at the same time. Otherwise it would begin somewhere in the middle, and look like a damaged file. Two calls with the same stream are not noticed. To read again, a program positions the same stream, or a newly opened one, where the file begins, and makes a new call. In Rust there is one iterator with one place: a program that loops over `&mut capture_reader` can leave the loop and go on later.
10. **An error that comes from the stream itself is the program's own.** If Spruit reports it, it does not change it. (Points 6 and 7 say which errors it ignores or tries again. An error met while reading ahead is reported only if the decoder comes to the missing bytes.) In .NET, the exception comes out as the stream threw it, such as an `InvalidDataException` of a stream that decompresses. In Rust, `ReadError::Io` holds the stream's `std::io::Error` unchanged. Spruit does not look for secrets or for an event's contents in either, unlike in its own errors, so a program has to know its stream before it logs them. Such an error counts in the order of the file, as decision 0080, point 7, says.

### Waiting and stopping

11. **The asynchronous call for a path keeps the caller's thread free while it waits.** That includes opening the file and checking it, which .NET does only in a blocking way: Spruit does it on another thread. The system can use other threads for the reads too. For an open stream, it depends on how the stream reads. Decoding a block keeps a thread busy in both. All other rules of decision 0080 for a path hold: the call checks the path, and each loop opens the file itself and closes it however the loop ends.
12. **A cancellation** ends an asynchronous loop with an `OperationCanceledException`. The token of the call counts, and also one that comes with `WithCancellation`. Spruit looks at them before and after it opens the file, and before each read, and hands them to the read. If a read completes the block that Spruit is working on, Spruit gives its events and any error before it looks at the tokens. After every other read it looks at once. It looks before it begins with each block, the first included, even if its bytes are already in memory. Spruit never leaves an open or a read behind that is still running. So a stream that does not listen to the token can hold the loop for as long as its read takes.

### Memory and the order of work

13. **Memory does not grow with the file.** A loop holds what decision 0080, point 4, says: a block as it is stored, the same decompressed, its events, in .NET the event that came out last, and what it has read ahead. It can also keep the bytes of the header until it has read them. The decoder's limits bound them: by default 64 entries, with a key and a value of 64 KiB each, so about 8 MiB and what frames them. Spruit never collects a stream in memory. It checks every size that stands in the file against the limits before it asks for memory.
14. **The order of building:** first the plain call for a path with its layer, as decision 0080 has it. The layer is made so that it can later serve a source that only goes forward and has no length. Then the asynchronous call for a path, with the asynchronous form of the layer, which the reads from storage need too. Then the reads from storage, and after them the calls for a stream.

## Consequences

- **The two languages have different calls.** For the same bytes and limits, and with the same knowledge of the length, both give the same events, and an error that the specification allows. (For some faulty `deflate` blocks it allows two, by CAP-32.) One specification and one set of cases serve both. The [overview](../design/overview.md) and [why Spruit](../design/why-spruit.md) no longer promise the same features.
- **A zip entry can be read as it is,** by the rules without a length. The program often knows the length, from the archive. A call that takes it can be added.
- **In Rust, a program that must not block arranges that itself,** for example with `spawn_blocking`. The closure and its result have to be `Send + 'static`. Once it runs, tokio cannot stop it: the loop has to look at a signal of the program's own between two blocks, and a read that hangs can prevent that. For an asynchronous handler, the program has to hand the blocks to another task, or run the handler from the blocking thread.
- **A program can meet an exception of a type that Spruit does not name,** if its own stream throws one.
- **The specification** has to say for each check of a length what happens without one ([CAP-23, CAP-26, CAP-27 and CAP-32](../../spec/capture-file.md#reading)). Only the comparison with the end of the file falls away: the limits are checked before Spruit asks for memory, as before. Where that changes an error, a shared case gets the errors that are allowed with a length and those without. Sizes that are known, such as a block's, are checked as before.
- **The shared cases** are to run with and without a length, and from streams that bring few bytes at a time.

## Alternatives considered

- **Overloads in .NET,** all under the name `ReadEvents`. A second one makes calls such as `ReadEvents(default)` ambiguous (decision 0080).
- **Stream items from the asynchronous calls,** as from memory. A handler for a partition's items would then fit a file too, but for its checkpoints, which cannot resume a partition. But a program that only wants to wait in another way would have to change what its loop does.
- **Only streams that can seek and know their length.** Every fault would have the better name. But an entry of a zip archive, which is the best reason for the call, could mostly not be read.
- **A length that the program gives.** It gives the better errors for a zip entry too. It needs a rule for a length that is wrong. It can be added later.
- **Collecting a stream without a length in memory first.** Every error would keep its name. But the memory would grow with the file.
- **Closing the stream after the loop.** It saves a line in a program that is done with it. But a program that still needs the stream, or something that it stands in, would find it closed.
- **Putting an error of Spruit's own in place of the stream's.** It could keep secrets out. But the program knows its own stream, and could not see any more what went wrong there.
- **An asynchronous call in Rust behind a feature of the crate,** so that only its users depend on tokio. The tie to its versions would stay for them.
