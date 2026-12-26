# 0096. Five faults for which Spruit refuses a Capture file

> *Spruit refuses a Capture file in five cases where another reader might pass over the fault: bytes after a compressed stream, a header with no block, bytes after a block's last event, a block of no events that gives data or lacks its compressed stream, and a part of a map whose stated size is wrong.
> Both decoders already do this, and the shared cases expect it.*

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20)

## Context

Capture writes its files in the Avro format. [The Capture file](../../spec/capture-file.md) says how a decoder reads them. For five faults it only proposed what a decoder does, although both decoders and the shared cases followed the proposals.

In each of the five, a decoder could go on without saying that anything is wrong. A block has no checksum. So a part that is missing, bytes that nothing accounts for, or a count or a size that does not fit can be the only sign of damage.

- **What we have seen.** The files of windows without events that were opened held a header and one block of no records ([Platform facts](../design/platform-facts.md)). We have never seen a compressed file from Capture, so we do not know how it would write such a window there. Nor do we know whether it writes maps with a size.
- **What a refusal means.** A normal read delivers the events that are due from the blocks before the fault, and none of the faulty block ([decision 0041](0041-nothing-of-a-faulty-block-is-delivered.md)). Then it ends with an error that names the fault and its place. Some starts and resumes have rules of their own ([0075](0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)).

## Decision

1. **Bytes after the end of a `deflate` stream are refused,** with `deflate-trailing-data`. A compressed block is one whole stream and nothing else ([CAP-16](../../spec/capture-file.md#codecs)). If a valid stream also goes over a limit on its decompressed size, the error is `limit-exceeded` instead, as decision 0040 says.
2. **A header with no block after it is refused,** with `truncated`. Avro asks for at least one block, and a file that was cut after its header looks just the same ([CAP-17](../../spec/capture-file.md#blocks)).
3. **In a block that says it has records, bytes after the last one are refused,** with `block-trailing-bytes`. They can mean that the block's count is too low, and that events would be lost ([CAP-20](../../spec/capture-file.md#blocks)).
4. **A block of no records gives no data** ([CAP-21](../../spec/capture-file.md#blocks)). If it gives any, once it is decompressed, it is refused with `block-trailing-bytes`. With `deflate`, it still has to hold a valid stream. One that gives nothing is accepted, and the decoder reads on. No bytes at all are not a stream, and are refused with `deflate-corrupt`.
5. **If a map block gives its size in bytes, that size holds** ([CAP-27](../../spec/capture-file.md#values)). A map can have several such blocks. The rule is for the file's metadata and for both sets of an event's properties. The check of the number of entries uses it, no entry is read past it, and the entries fill it exactly. The table there names the error for each way in which it can be wrong.

## Consequences

- **A file that another Avro reader accepts can stop Spruit.** A read that comes to the same fault again stops there again.
- **Sound events of the faulty block are held back too.** If the hub no longer has them, a normal read offers no way to get them (0041).
- **If Capture ever writes one of these forms, Spruit stops at sound files** until it is changed.
- **To loosen a rule later is easier than to make it stricter.** Files that could be read stay readable. But a fault that Spruit reports today could then go unnoticed. To make a rule stricter would stop programs at files that they could read before.
- **Not every wrong count or size is found.** Damage that still fits together goes unnoticed, as before.
- **A decoder that replaces Spruit's** does not change points 1, 2 and 4, since Spruit reads the blocks itself. For point 3, the decoder has to say that it used all of the block's bytes, and Spruit has to trust that. For point 5, Spruit checks the file's metadata itself, and has to trust the decoder with the maps in the events ([decoder boundary](../design/decoder-boundary.md#what-spruit-checks-and-what-it-cannot)).

## Alternatives considered

### Pass over bytes after a compressed stream (point 1)

Files with padding would be read. The block's events would still be counted. But Spruit could not tell padding from damage, and would say nothing of either.

### Pass over data that the count leaves out (points 3 and 4)

Files with padding would be read here too. But the bytes that are left can be events, if the count is too low. Spruit would lose them and say nothing.

### Take a header with no block for a file without events (point 2)

Some general libraries write such a file when there are no records. But a file that was cut after its header would then pass for proof that Capture had nothing to store.

### Take a compressed block of no records and no bytes as empty (point 4)

The block does not hold a valid stream, though no event could be lost by it: there are no bytes in which one could be. Spruit would not notice that the stream is missing. It would help only if Capture wrote its empty blocks this way. If such a file is found, this point should be looked at again.

### Ignore the size of a map block (point 5)

If only the size is wrong, the entries would still be read. But if the size and the entries disagree, nothing says which of them is wrong. If it is the entries, Spruit could take bytes of the next field for them, and give wrong properties without an error.

## References

- [Decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md): which files are read, and the boundary for another decoder.
- [Decision 0040](0040-how-a-deflate-block-is-refused.md): the other faults of a compressed block.
- [Avro 1.12.0, object container files](https://avro.apache.org/docs/1.12.0/specification/#object-container-files).
