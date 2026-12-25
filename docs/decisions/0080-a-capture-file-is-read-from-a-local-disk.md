# 0080. A Capture file on a local disk is read with a plain call, one block at a time

> *A program names a Capture file on a local disk and gets its events in a loop, as from a file in memory. Spruit decodes one block of the file at a time, so a large file does not have to fit into memory. The call blocks the thread while it reads. A fault in the file gives the error of decision 0043, and a fault of the disk an ordinary I/O error.*

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) (point 2, for a file on a local disk)
- **Issue:** [#30](https://github.com/pcshrosbree/spruit/issues/30)

## Context

[Decision 0074](0074-the-plain-read-of-a-file-in-memory.md) gives a program that holds a Capture file as bytes a loop over its events. The decoder behind it needs one block at a time. But a program with a file on disk has to load the whole file first, and a hub can be set up so that Capture writes files of about 500 MB.

Decision 0039, point 2, wanted reads from a disk to be asynchronous only, because a disk can make a program wait. For a simple tool that reads local files, that is a cost without a gain. In Rust it would have to set up an executor for this one call.

## Decision

1. **There is a plain call that reads a file on a local disk,** next to the one for a file in memory. The program gives the file's path:

   | | .NET | Rust |
   | --- | --- | --- |
   | The call | `CaptureFile.ReadEventsFromFile(path)` | `LocalCaptureFile::open(path)?.blocks()` |
   | One step of the loop | An `EventHubsEvent`, as from memory | A `Result<CaptureBlock, ReadError>`, as from memory. The iterator is `CaptureBlocks` there too |
   | The file is opened and its header read | At the first step of each loop | In `open` |
   | A fault in the file | `CaptureFormatException` | `ReadError::Capture` |
   | A fault of the disk or the path | An exception of .NET's standard types, such as `FileNotFoundException`, `UnauthorizedAccessException` or `IOException` | `ReadError::Io`, with a `std::io::Error` in it |
   | The file is closed | When the loop ends, or its enumerator is disposed, as `foreach` does also when it is left early | When the value and its loops are dropped |

2. **It gives the same events and the same errors about the file** as the read of the same bytes from memory. [Decision 0074](0074-the-plain-read-of-a-file-in-memory.md) holds for both, but for what this record says about the disk.
3. **Each loop starts at the first event and is independent of the others.** Several can run side by side, each with its own place and its own buffers. In .NET, the call checks the path and makes it absolute, and each loop opens it again: a file that has taken the old one's place is read from the next loop on. In Rust, all loops of one value read the file that `open` opened, with the header and the length that it had then. To read another file at the same path, the program calls `open` again.
4. **Spruit's own memory does not grow with the file.** Each loop decodes one block at a time. It holds the block's bytes as they are stored, the same decompressed if the file is compressed, and its events. In .NET it also holds the event that came out last. The header needs memory too, and so do bytes that are read ahead: never more than the decoder's limit for one stored block. What a program keeps is its own. The decoder checks every length as it does for a file in memory ([CAP-23 and CAP-32](../../spec/capture-file.md#reading)), before it asks for memory or for bytes of the file.
5. **Only regular files can be read.** The file system can be one on the network. Spruit checks the file that it has opened, and not the path alone. A folder, a pipe or a device gives an I/O error, and the open must not wait for the other end of a pipe. An empty file gives the same error as no bytes in memory.
6. **The file must not change while it is read,** and in Rust not as long as the value is used. Spruit reads from the file that it opened, and nothing beyond the length that this file had then. Whether somebody can rename or delete it meanwhile depends on the operating system. Spruit notices a change in two cases, and then gives an I/O error, an `IOException` in .NET and a `ReadError::Io` in Rust. The error ends the loop, or, if Rust's `open` meets it, there is none:
   - The decoder needs bytes that lie before that length, and a read brings none. (If it brings some, but fewer than asked for, Spruit goes on reading.) Rust's `open` needs the header only.
   - Spruit finds a fault in the file, asks for the length again, and it is another one. If the length cannot be had, that I/O error is given.

   Every other change can go unnoticed or look like damage. That includes a file whose writer pauses in the middle of a block. Spruit does not ask for the length after a read without a fault.
7. **Faults count in the order of the file,** and the good events before one come out first, as from memory. If reading ahead fails, that error waits until the decoder needs the bytes that are missing. So a block that has been read in full is decoded and checked as from memory, and the events and the error that are due from it come before that of the disk. A block that could not be read in full gives no events. In Rust, `open` can fail as it opens and checks the file, asks for its length, or reads the header. If it fails to read further ahead than the header, it does not report that: each loop reads the blocks that it needs itself.
8. **The error says whether another try can help:**

   | The loop ended with | Another try |
   | --- | --- |
   | An error about the file | Fails again, with the same bytes |
   | An I/O error | Can succeed, depending on the error. For a file that has changed, Spruit makes the error itself. A program cannot tell it from every other I/O error by its code |
   | A lack of memory that is reported | Can succeed |

   Spruit does not try again by itself. After an error the loop gives nothing more. A new loop begins at the first event, so a program that has already handled some keeps track of them itself.
9. **Below, one internal layer brings the bytes for every read.** The decoder asks for so many bytes from a place in the file. It never touches a disk or a network itself. For a file in memory the layer hands over a slice, for one on a disk it reads, and for one in storage it follows [decision 0072](0072-the-storage-library.md). It tells bytes that are not there yet from the end of the file. The layer is built first, with the read from a disk as its first user, and the reads from storage come after that.

This does not decide whether there is an asynchronous read of a file on a disk as well.

## Consequences

- **A program that must not block runs the opening and the loop on another thread,** for example with `Task.Run` in .NET or `spawn_blocking` in tokio. A file on a network drive can block for long. A step that has begun cannot be cancelled. A program can leave the loop between two steps, and then does not see an error that was still to come.
- **An I/O error need not say where in the file it happened, and does not name the last event that came out.** Neither does a lack of memory.
- **An error can hold the path.** The error about the file names it by the rules of [CAP-33](../../spec/capture-file.md#errors), which can shorten a path or leave it out. A .NET exception can repeat the whole path. So if CAP-33 would not keep the path as it is, Spruit throws an exception of the same standard kind without it, and without the original. That is the case for a URL with its signature in the query, as Azure's signed URLs have it, if a program gives one as a path by mistake. Any other path can stand in an error, and so in a log, in .NET also with the folder that a relative path was found in. It can hold a person's name. That an error holds no secret, as CAP-33 says, rests here on the program: the documentation says that the path and its folder must hold none.
- **In Rust, `ReadError` gets a case.** The read from memory never gives it.
- **It has no options yet,** as the read from memory has none.
- **The specification gets its rules when this is built.** Every shared case of a Capture file is then to run from memory, from a source that brings no more than it is asked for, and from one that reads ahead, within a bound. All three have to give a result that the case allows. Faults of the disk need tests of their own.

## Alternatives considered

- **Asynchronous only, as before.** One rule for everything that can wait, and a program could wait for the disk without holding a thread of its own. Simple tools would pay for it.
- **An open stream in place of the path:** a `Stream` in .NET, `impl Read + Seek` in Rust. It would serve more sources, if they can seek and know their length. Many streams that decompress cannot. It also raises questions that a path does not: who closes it, where in it the file begins, and whether two loops can share it. It can be added later under a name of its own.
- **A second `ReadEvents` in .NET, for a path.** One name for both. But `ReadEvents(default)` in C#, and in F# some uses of the method as a value, would no longer compile without a type. And today's call never waits, while this one does. .NET itself has such pairs, such as `LoadCertificate` and `LoadCertificateFromFile`.
- **`CaptureFile` for both in Rust.** Its values borrow the bytes and cannot fail because of a disk. One type could stand for either. But then the type alone would no longer tell a program that reading cannot fail because of a disk.
- **Mapping the file into memory.** It needs no buffer for the stored bytes. But if the file gets shorter, the operating system can stop the whole program, and in Rust it needs `unsafe`.
- **An error of its own for a file that has changed.** It would be one more name for something that a program treats like an I/O error.
