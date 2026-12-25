# 0043. The public error for a refused Capture file

> *When Spruit refuses a Capture file, a program is to get one public error, in .NET and in Rust. It says what is wrong, in which file and where. Only Spruit can create it. A lack of memory is not such an error, since the file is not at fault.*

- **Status:** Superseded in part by [0084](0084-a-file-name-in-an-error-keeps-its-windows-prefix.md)
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20)

## Context

A program that reads Capture files has to tell a damaged file from a failed download, and wants to report which file it is and where the damage is. A file can also be refused that is sound: it goes over a limit, or its schema or codec is one that
Spruit does not read. [The specification](../../spec/capture-file.md#errors) names 22 such errors and says what each one carries. The decoders of both languages gave them as internal types, which a program cannot name.

## Decision

1. **There is one public error for all of them.** Its kind says which of the specification's errors it is.

   | | .NET | Rust |
   | --- | --- | --- |
   | The error | `CaptureFormatException`, derived from `Exception` | `CaptureFormatError` |
   | Its kind | `CaptureError` | `CaptureErrorKind` |
   | The name of a limit | `CaptureLimitName` | `CaptureLimitName` |

2. **It carries** the kind, the file's name if it is known, and the position in the file if the fault has one. For a fault in a record, it adds the record's number in its block and the position in the block's decompressed data. For a limit, it adds
   the limit's name and value.
3. **The member for the file is `FileName` in .NET and `file_name()` in Rust.** It holds a blob's name, a path, or a URL without the user part, the query and the fragment. The error holds no secret and no event's contents ([CAP-33](../../spec/capture-file.md#errors)).
4. **A program cannot create the error.** So every one comes from Spruit and has a kind.
5. **The kinds and the limits' names can grow.** Code that reads one has to cope with a value that it does not know.

## Consequences

- **A lack of memory is a different failure.** In .NET it is `OutOfMemoryException`. In Rust, where the decoder reports one, it stays internal until the reader's error type takes it in, as a case of its own.
- **A program that tests its own error handling cannot make one of these errors directly.** Once a public call reads files, it can read a damaged one instead. A way to create one can be added later without breaking a program.
- **A name is cut at the first `?` or `#`,** also if it is a file's real name. Names in Capture's default format have neither. Some names are not kept at all, such as one with an `@` or a control character; CAP-33 lists them.
- **How a program learns whether another try is worth it** stays open ([the API](../design/api.md#when-a-read-fails)).
- **A decoder that replaces Spruit's cannot create the error either.** What a program sees when such a decoder refuses a file is settled when that boundary is built ([decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).

## Alternatives considered

- **`CaptureError` for the kind in Rust too.** The two languages would match, but in Rust a type of that name is expected to be the error itself. `io::Error` and `io::ErrorKind` in the standard library are the model.
- **`Source` for the file in .NET.** Every .NET exception already has a member of that name, with another meaning.
- **`BlobName`.** It is more exact for a blob, and wrong for a file on disk.
- **`CaptureLimit` for the name of a limit.** It is one letter away from `CaptureLimits`, the settings.
- **The three standard constructors of a .NET exception.** An error made with them would have no kind.
- **`InvalidDataException` as the .NET type or its base.** It is sealed, and it has no place for the kind, the file or the position.

## References

- [Exceptions that consumers see](../contributing/dotnet.md#exceptions-that-consumers-see): the principles that this follows in .NET.
- [Decision 0023](0023-naming-rules-for-the-public-interface.md): the Event Hubs connector may use protocol words in its public names.
