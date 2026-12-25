# 0040. How a `deflate` block is refused: two limits on its size, and one error for a faulty stream

> *Spruit limits how many bytes a compressed block and a compressed file may decompress to, and not how far a block expands. A stream that is faulty or ends too early gives one error. If such a stream also goes over a
> limit, .NET and Rust may name a different error for it. That is the only fault for which they may.*

- **Status:** Superseded in part by [0075](0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md) and [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20)

## Context

A Capture file can be compressed with `deflate`. Spruit supports that, although nobody working on it has seen such a file from Capture. Each language decompresses with a library that it does not control, and the two libraries do not tell
the same things about a stream that they cannot read.

- **A small file can hold a huge one.** So decompression needs limits. A limit on the ratio of the two sizes is a common one. But [`deflate` never gives more than 1,032 bytes for one](https://www.zlib.net/zlib_tech.html), and valid data
  can come close to that.
- **"Not valid" and "cut short" are hard to tell apart.** For some faulty streams one library says that the data is wrong, and the other only that it ended too soon. A program does the same in both cases.
- **A stream can be faulty and too large.** Which of the two a decoder meets first depends on how its library reads ahead and hands out its output. When .NET's reports a fault, it does not say how much it had written by then.

## Decision

1. **Two limits bound decompression:** the bytes of one block and the bytes of all blocks of a file, each decompressed. There is no limit on how far a block expands.
2. **A stream that is not valid, or that ends too early, is `deflate-corrupt`.** There is no error of its own for a stream that is cut short.
3. **A valid stream that goes over a limit is `limit-exceeded`** in both languages, also if bytes follow its end.
4. **If a stream is faulty and a decoder goes over a limit while it reads it, the decoder may give either error,** at the same position. Both are true of the stream.
5. **Each language tests point 4 for itself.** A shared case has one expected result, so the shared cases hold only streams with one right answer.

[CAP-16, CAP-31 and CAP-32](../../spec/capture-file.md) state these rules.

## Consequences

- **An exception to a rule of the project,** that .NET and Rust give the same results for the same input. The events before the block are the same, both refuse it, and both name the same place. Only the error's name may differ. A test that
  compares the two on such a file has to accept both.
- **It was tried on 20.1 million streams,** every one of up to three bytes and 3.3 million random ones, against a strict reader written from [RFC 1951](https://www.rfc-editor.org/rfc/rfc1951) for this purpose. No stream broke the rules above. That is evidence and not a proof.
- **A user who gets `limit-exceeded` may raise the limit,** and then learn that the file is damaged.
- **A program cannot tell from the error whether a stream was cut short.** A file that was cut off is another matter: its last block fails before anything is decompressed ([CAP-2](../../spec/capture-file.md#reading)).
- **Each stream is read once.** Neither decoder needs a second pass to find out which fault came first.
- **A strict user cannot refuse a file for its ratio alone.** They can lower the two limits.

## Alternatives considered

### A limit on how far a block expands

At 1,032 it can never refuse a valid stream, and any lower value could refuse a file that is sound. The two limits on bytes bound the data that comes out, and the memory for it, in either case.

### A separate error for a stream that is cut short

It would say a little more. But the two libraries disagree about which streams are cut short, so either the languages differ there as well, or one of them has to check the stream itself.

### Always the fault that comes first

This is the rule for every other fault ([CAP-2](../../spec/capture-file.md#reading)). Here it was tried: .NET read such a block a second time, and one kind of stream still came out differently. An exact order would need another decompressor in .NET, or one of our own, for
a file that is refused either way.

### Always `limit-exceeded`, or always `deflate-corrupt`

One name would do if both decoders could always tell that the other fault is there too. A decoder that stops at a limit has not seen the rest of the stream, and one that stops at a fault does not know how much would have come after it.

## References

- [Decision 0012](0012-hand-written-avro-decoder.md): Spruit's own decoder, with both codecs.
- [Decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md): a user can raise the limits.
