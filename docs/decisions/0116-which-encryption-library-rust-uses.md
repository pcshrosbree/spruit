# 0116. Which encryption library Rust uses for storage on Linux and macOS

> *On Linux and macOS, Spruit encrypts its connections to storage with the library that the program has set for its process. If the program has set none, Spruit uses `aws-lc`. Spruit is tested with `aws-lc` alone. On Windows, nothing changes.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md) (point 3, for Linux and macOS)
- **Issue:** none

Spruit reads nothing from Azure yet, so "Spruit does" means the design. We read documentation and source code for this record, and ran nothing.

## Context

[Decision 0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md), point 3, says that Spruit itself chooses the encryption for storage in Rust: what Windows brings on Windows, and the library `aws-lc` on Linux and macOS.

**On Linux and macOS, that doesn't always hold.** Spruit encrypts these connections with the crate `rustls`, through its HTTP client `reqwest`. `rustls` leaves the calculations to another library. A program can set that library once for its whole process, and `reqwest` then uses it. Only if none is set does `reqwest` use `aws-lc`.

**`rustls` is made that way on purpose.** [Its documentation](https://docs.rs/rustls/0.23.49/rustls/crypto/struct.CryptoProvider.html) says that an application should be able to choose one library, and have that apply to all its TLS connections, also to those that other libraries make.

## Decision

1. **On Linux and macOS, Spruit uses the encryption library that is set for the process.** If none is set, it uses `aws-lc`.
2. **On Windows, Spruit goes on using what Windows brings.** What a program sets in `rustls` has no effect on Spruit there.
3. **Spruit's own tests use `aws-lc` alone.** The documentation says so.
4. **The documentation says how to choose another library.** The program makes a `CryptoProvider` of `rustls` with that library, and calls `install_default` on it early in `main`, before it uses Spruit. Its version of `rustls` has to be the one that `reqwest` uses, today 0.23.

This holds for storage. Which encryption Rust uses for the connection to a hub is not decided yet.

## Consequences

- **A program chooses once, and that holds for Spruit too.** A company that has to use a certain library can do so.
- **A fault in the library that is set also affects Spruit's connections to storage.**
- **Another library in the same process can set one first.** To be sure of its choice, the program has to come before all of them.
- **If the program uses another version of `rustls` than `reqwest`, Spruit doesn't see its choice.** Spruit then uses `aws-lc`, without a warning.
- **`aws-lc` is built even if the program uses another library.** So on Linux and macOS, building Spruit with its feature `storage` still needs a C compiler.
- **Spruit's code doesn't change for this,** and it takes no further dependency.

## Alternatives considered

- **Spruit always uses `aws-lc`, whatever the program has set.** There would be one library to test. But Spruit would ignore the program's choice without a warning. It would also have to set up `rustls` itself, with two more dependencies of its own, and their versions would have to match those of `reqwest`.
- **An error if the program has set another library.** Nobody would use an untested one by mistake. But a company that has to use a certain library could not use Spruit at all.
