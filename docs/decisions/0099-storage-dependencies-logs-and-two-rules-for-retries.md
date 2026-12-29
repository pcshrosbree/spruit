# 0099. Storage dependencies, their logs, and two rules for retries

> *Spruit asks for `Azure.Storage.Blobs` 12.30.2 or later in .NET and `azure_storage_blob` 1.1.0 or later in Rust. A Rust program can leave storage out with a Cargo feature, `storage`, which is on by default. Spruit switches off the library's logs and traces in .NET. In Rust, the program chooses what to keep.
> If a program cancels, that goes before any error of a storage request that Spruit has not reported yet. If a retry strategy holds a try back, Spruit pauses for 100 milliseconds before it asks again.*

- **Status:** Superseded in part by [0107](0107-when-spruit-fetches-a-new-token-for-storage.md), [0116](0116-which-encryption-library-rust-uses.md) and [0130](0130-more-exact-rules-for-reading-files-from-storage.md)
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0027](0027-core-packages-take-only-needed-dependencies.md) (point 4, with one exception for a Cargo feature); and for Rust, [0059](0059-a-hubs-settings-are-plain-data.md) and [0072](0072-the-storage-library.md) (under "Consequences", that every program takes `azure_core` and the storage library)
- **Adds to:** [0072](0072-the-storage-library.md) (the versions, and the libraries' logs and traces), [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (point 4, how long the short wait is; and what follows if `Ended` fails while a request is ending) and [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (point 9, on other errors than the end of a limit)
- **Issues:** [#20](https://github.com/pcshrosbree/spruit/issues/20) and [#106](https://github.com/pcshrosbree/spruit/issues/106), in part

Reading from Azure Storage is not built yet.

## Context

[Decision 0072](0072-the-storage-library.md) chose Microsoft's storage libraries. It left open which versions Spruit asks for, and what happens to the libraries' own logs and traces. In Rust, two more questions come with them.

**Encryption.** The Rust library's own setting for encryption brings `aws-lc`, which contains C code. Building a program would then need a C compiler on every system. On Linux and macOS, one usually comes with the linker that Rust needs anyway. On Windows on ARM, it would be an extra part of Visual Studio's build tools. The usual replacements, `ring` and OpenSSL, need a C compiler on Linux too.

**Size.** `spruit-eventhubs` brings 8 crates today. With storage, it would be about 120 to 150. On a busy machine, the first build of a small project took about 3 minutes with the storage crates and 12 seconds without, not counting downloads.

We looked up versions, licences and logging in the package listings and the source code, on 25 and 26 December 2026.

## Decision

### The libraries

1. **In .NET, Spruit asks for [`Azure.Storage.Blobs` 12.30.2](https://www.nuget.org/packages/Azure.Storage.Blobs/12.30.2) or later.** That was the newest version that is no preview.
2. **In Rust, it asks for [`azure_storage_blob` 1.1.0](https://crates.io/crates/azure_storage_blob/1.1.0) or later.** That, too, was the newest version that is no preview. Spruit also asks for a network client, `reqwest`, through `azure_core`. It does not turn on automatic decompression, since it asks for an exact range of bytes and checks how many come. Another dependency of the program can turn it on for Spruit too. A test has to cover that case.
3. **In Rust, Spruit chooses the encryption itself, through `reqwest`:** what Windows brings on Windows, and `aws-lc` on Linux and macOS.
4. **In Rust, storage is a Cargo feature of `spruit-eventhubs` with the name `storage`, on by default.** Without it, the crate reads files from a disk and from memory, and brings only the crates that it needs for that. Decision 0027 allows no Cargo feature for optional support. This is an exception: storage is part of what the package is for, but it brings many crates. NuGet has no such switch, so in .NET the library always comes with the package.

### Their logs and traces

5. **In .NET, Spruit switches off the library's logs and traces for the client that it makes.**
6. **In Rust, the program decides.** The library writes through `tracing`, and Spruit cannot switch off its entries alone. The documentation says how to leave out those of `azure_core` and `typespec_client_core`. The library logs the addresses of requests and some headers, and normally hides the token. It also has a Cargo feature with the name `debug`, which removes that protection, for Spruit's requests too. The documentation warns of it. Choosing the log level `debug` does not have that effect.

   In both languages, Spruit reports its requests itself ([decision 0091](0091-what-spruit-does-for-traces.md)).

### Two rules for a request with several tries

7. **If the program cancels before Spruit has reported an error of a storage request, the cancellation goes first.** Until now, only the end of a limit was settled. The rule now also holds if the retry strategy gives up, if Spruit may not try again, as without a token or if the account's name was never found, and if it cannot renew a token.
   - A whole answer still counts, if Spruit has not yet acted on the cancellation (0093, point 8).
   - If `Ended` fails while the request is ending because of the limit, a cancellation or a failure after which Spruit does not try again, that first cause counts, and the failure of `Ended` only goes to the log, by its type; in Rust, Spruit catches a panic of `ended` for this, but a program built to abort on a panic ends in every case.
   - Nothing else changes for an exception or a panic of the strategy (0093, points 21 and 22), or for a stream of the program's own (0082, point 12, and 0093, point 10).
8. **After a strategy has held a try back, the short wait is 100 milliseconds.** That is the wait before Spruit asks again (0090, points 3 and 4). It ends sooner if the program cancels or the limit is over. No setting changes it.

## Consequences

- **`Spruit.EventHubs` brings four more packages than `Azure.Core` does with what it needs,** `Apache.Arrow` among them. That makes 20 packages on .NET 10 and 12 on .NET 11. Spruit does not use Arrow. Decision 0072 allows it.
- **Building a Rust program with `storage` on Linux or macOS needs a C compiler.** Running it does not.
- **On Windows, we found no crate among those for storage that compiles C.** We only looked at the lists of crates. The first pull request that adds them has to show that the builds pass on Linux, macOS and Windows on x64. Windows on ARM is untried.
- **`azure_identity` brings `aws-lc` by itself, with its default settings.** The documentation says how to turn that off. Signing in then uses the same encryption as Spruit.
- **There are two kinds of encryption to test,** and the Rust crate has to be built and tested with the feature and without it.
- **Some public types of the Rust crate exist only with `storage`.** If one dependency in a program turns the feature on, it is on for all that use the same version of the crate. The feature's name is public, so changing it would break programs.
- **A .NET program cannot see what the library does inside.** What Spruit reports has to be enough.
- **A Rust program's log can hold entries of the storage library.** Spruit's promise that its own logs hold no secret does not cover them.
- **A cancellation can hide why a storage request failed.**
- **Each time a strategy holds a request back, the next try can come 100 milliseconds later.** Without a limit, a strategy can hold a request back for ever.

**Still open:**

- Whether events that have already arrived still come out when a program cancels a read from storage.
- Whether a program can bring an HTTP client of its own. That is for a later decision.

## Alternatives considered

- **`Azure.Storage.Blobs` 12.29.2,** the last version without `Apache.Arrow`. But security fixes may come only in newer versions.
- **`aws-lc` everywhere.** There would be one kind of encryption to test. But building on Windows would need a C compiler, and on ARM an extra part of the build tools.
- **To ask each program for an HTTP client.** Spruit would bring no encryption. But no program could read from storage before it has made a client, with its time limits, redirects and certificates.
- **`graviola` or `rustls-rustcrypto`,** which need no C compiler. The first calls itself very new, and the second says that it is not for production.
- **The feature off by default.** Everyone who reads from Azure would have to turn it on first.
- **No feature.** Every program would get all the crates.
- **To silence every `tracing` entry inside a request in Rust.** That would also hide the entries of a sign-in or an HTTP client of the program's own, and miss what the library does in the background.
- **To let the other error go before a cancellation.** A program that has cancelled would still get an error that it does not expect.
