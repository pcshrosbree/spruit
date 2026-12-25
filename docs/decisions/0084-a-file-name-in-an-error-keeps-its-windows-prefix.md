# 0084. A file's name in an error keeps a leading `\\?\`

> *An error about a file names it, but cuts the name at the first `?` or `#`, so that the signature of a signed URL stays out. Some Windows paths begin with `\\?\`, and of those only `\\` was left. Now this beginning stays, and the rest of the name is judged as before.*

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0043](0043-the-public-error-for-a-refused-capture-file.md) (the consequence that says where a name is cut)
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20)

## Context

[Decision 0043](0043-the-public-error-for-a-refused-capture-file.md) cuts a file's name at the first `?` or `#`, also if that is part of its real name. In a path such as `\\?\C:\data\events.avro`, the first `?` is the third character. The error then names the file `\\`, whichever it was. Such paths are ordinary on Windows: Rust's `std::fs::canonicalize` returns them. Since [decision 0080](0080-a-capture-file-is-read-from-a-local-disk.md), a program can give Spruit a path.

## Decision

1. **If a name begins with `\\?\`, those four characters stay in it and are not judged.** The rest is judged as every name was before: it is cut at its first `?` or `#`, and there is no name if nothing is left of it or if it does not pass the checks of [CAP-33](../../spec/capture-file.md#errors).
2. **Only this beginning counts, once, and exactly as it stands here.** No other one is skipped.
3. **The rule is the same on every system and for every name,** a blob's too.

## Consequences

- **An error names such a file by its path.** For example, `\\?\C:\data\events.avro` stays whole.
- **A signed URL still loses its signature,** also behind this beginning.
- **Logs can show these paths whole,** in .NET also in an exception of the disk itself. A path can hold a person's name, or a secret that no check recognises. As decision 0080 says, it is up to the program to keep secrets out of it.
- **The shared cases do not show this rule,** since they hold no file names. Each language tests it by itself.

## Alternatives considered

- **To leave it as it was.** The file is read all the same. But a program that reads many files would have to keep track itself of which one was bad.
