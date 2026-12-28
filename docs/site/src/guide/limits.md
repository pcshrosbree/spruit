# Limits when you read a Capture file

> *Spruit reads one Capture file, from a disk or from memory, in .NET and Rust. This page has what that read can't do, what happens at each limit, and what you can do about it.*

## If something goes wrong

The events before the fault come out first. Then the read ends with an error, and nothing more comes.

The error says where the fault is:

- **In the file:** a `CaptureFormatException` in .NET, a `ReadError::Capture` in Rust. The file is damaged, goes over one of the [decoder's limits](#the-decoders-limits), has a schema or a codec that Spruit doesn't read, or has an event that can't be used.
- **On the disk:** an `IOException` or an `UnauthorizedAccessException` in .NET, a `ReadError::Io` in Rust. Spruit couldn't open or read the file, or noticed that it had changed. The disk may have failed, the file may be missing, or the program may lack permission to read it.
- **In the memory:** an `OutOfMemoryException` in .NET, a `ReadError::OutOfMemory` in Rust. There isn't enough of it, and [not every lack of memory ends like that](#memory).

What this means for your program:

- **Only an error about the file names the last event that you got,** by its sequence number, if there was one.
- **Of a block that can't be decoded, no event comes out.** A Capture file stores its events in blocks. If a block can be decoded and one of its events can't be used, you still get the earlier events of that block. An event that can't be used has no usable time, an empty offset, or a sequence number that doesn't rise.
- **Don't collect everything in one call.** In .NET, `ToList()` throws, and gives no list. In Rust, collecting the blocks into one `Result` gives the error alone. In both cases, the good events are lost. In .NET, add each event to a list in a loop. In Rust, an event borrows from its block, so keep the blocks, or copy the fields that you need.
- **In Rust, don't use `flatten` on the blocks.** It passes over an error in silence.

[Keep the good events of a damaged file](../samples/keep-good-events.md) shows how.

## What one file can't tell you

- **A file that was cut off exactly between two blocks looks whole.** No error comes. If you know how long the file has to be, compare that first.
- **One file can't show whether events are missing** before its first one or after its last one.
- **A jump in the sequence numbers proves nothing by itself.** An event hub can skip numbers.
- **A file has no signature, and a block no checksum.** Whoever can write to the place where it is stored can make up events. Damage that leaves the data valid goes unnoticed.
- **Capture itself can lose something.** It can change or leave out values, and some messages can stop it for a partition. Spruit can't bring back what Capture didn't write. The [known limitations](../../../design/known-limitations.md) have the details.

## Which files it reads

- **Two schemas:** the ones that we know from Event Hubs Capture. They differ in whether a property can be null. Spruit is no general reader for Avro files.
- **Two codecs:** `null`, which is no compression, and `deflate`.
- **The JSON of the schema can be nested 64 levels deep at most.** If it goes deeper, the error is `InvalidSchema` in both languages. This limit is fixed.

With another schema or codec, the read ends before the first event. In Rust, `open` gives such an error already. In .NET, it comes when the loop begins.

## A file on a disk

- **Keep the file unchanged during the read.** In Rust, that is as long as your program uses the `LocalCaptureFile`. Spruit notices only some changes. Others can go unnoticed, or look like damage. What is added behind the length that the file had when it was opened is not read.
- **Keep secrets out of the path and its folders.** An error can show the path. Spruit leaves out what looks like a secret, but can't find every one.
- **Check a path that comes from somebody else.** Spruit follows links, and doesn't keep the read inside a folder. Give it none of the system's own files, such as those under `/proc` on Linux.
- **Only a regular file can be read,** or a link to one. A folder, a pipe or a device gives an error, with [rare exceptions](../../../design/security-model.md#paths-on-a-disk).
- **If the disk fails,** Spruit doesn't try again. A new read begins at the first event.
- **On a 32-bit system, Rust reads only files smaller than 4 GiB.** For any other, `open` gives `ReadError::Io`.

## A file in memory

`CaptureFile.ReadEvents` in .NET and `CaptureFile::open` in Rust read a file whose bytes are all in memory. In .NET, keep the bytes unchanged while the loop runs. They have to fit into one `ReadOnlyMemory<byte>`, which holds about 2 GB.

## Threads and waiting

- **The plain read of a local file blocks its thread** while it waits for the disk: `ReadEventsFromFile` in .NET and `LocalCaptureFile` in Rust. It has no time limit. If the disk or a network drive hangs, so does the read.
- **Decoding keeps a thread busy,** also if the file is in memory. It has no time limit either.
- **In Rust,** open the file and go through its blocks on another thread if your program is asynchronous, for example inside tokio's `spawn_blocking`.
- **.NET has an asynchronous read too,** `ReadEventsFromFileAsync`. It leaves your thread free while it waits for the disk, and has a thread of its own for that in each loop.
  - **Each step of the disk may take five minutes,** unless you set another limit, of up to about 49 days, or none. If one takes longer, the loop normally ends with a `TimeoutException`.
  - **If you cancel,** the loop ends with an `OperationCanceledException`. Events of a block that has been read already can still come before it.
  - **If closing the file fails, takes too long, or you cancel meanwhile,** the loop ends as it would have, and the file can still be open.
  - **A step that hangs can stay behind,** with its thread, its memory and the open file. While 16 or more ended loops of the process have left one behind, a new loop fails with a `TooManyPendingReadsException`.
  - **Use `await foreach`.** If you call `GetAsyncEnumerator` yourself, call `DisposeAsync` too, also after a cancellation.

[Read in an asynchronous program](../samples/read-on-another-thread.md) shows this in each language.

## Memory

**A local file can be larger than the memory,** because Spruit decodes one block at a time. But one block can need much, and what your program keeps comes on top.

**Limit the memory of a program that reads files from others.** In our tests, crafted files of less than 1 MB needed almost 2 GB in .NET and about 700 MiB in Rust. Others may need more.

What happens if there isn't enough memory:

- **In .NET,** the loop throws an `OutOfMemoryException`.
- **In Rust,** the read ends with `ReadError::OutOfMemory` if the system refuses memory for the schema's text, a block's data or the events. If one of a few small allocations fails, the process ends instead.
- **On Linux,** the system can end a process that goes over a container's memory limit. Then no error comes from Spruit.

## The decoder's limits

A sound file can go over one of these limits too. The read then ends with an error, after the events of the blocks before. In .NET it is a `CaptureFormatException` whose `Error` is `CaptureError.LimitExceeded`, in Rust a `ReadError::Capture` of the kind `CaptureErrorKind::LimitExceeded`. The error names the limit and its value.

| Limit | Today |
| --- | --- |
| Bytes in one block, as stored | 128 MiB |
| Bytes in one `deflate` block, decompressed | 128 MiB |
| Bytes in all blocks of a `deflate` file together, decompressed | 1 GiB |
| Events in one block | 1,048,576 |
| Entries in one of an event's two property maps | 16,384 |
| The calculated size of all events in one block | 512 MiB |
| Entries in the file's metadata | 64 |
| Bytes in one key or value of the metadata, the schema included | 64 KiB |

**The calculated size is not the memory in use,** which can be much larger. It counts 96 for each event and 40 for each property. To that it adds the bytes of offsets, times, bodies, keys, and values that are text or bytes, all as stored ([the exact rule](../../../../spec/capture-file.md#limits)).

**A program can't set the limits yet,** and their values can change before the first release. If a file that Capture wrote is refused, please [tell us](https://github.com/pcshrosbree/spruit/issues): we don't know how large Capture makes a block. Don't attach the file, since it holds your events.

## What comes along

- **In Rust,** the default feature `storage` brings Microsoft's storage library, an HTTP client and more than 120 crates in all. On Linux and macOS, building them needs a C compiler. Nothing public uses the feature yet. You can turn it off with `--no-default-features`, as long as no other dependency turns it on.
- **In .NET,** the package brings Microsoft's libraries for storage and for AMQP, and neither can be left out. No public API uses them yet.

[Evaluate Spruit for your company](evaluate.md#what-comes-along) has the numbers.
