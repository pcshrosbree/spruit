# 0072. Capture's files are read with Microsoft's storage libraries

> *The Event Hubs connector reads Capture's files with `Azure.Storage.Blobs` in .NET and `azure_storage_blob` in Rust, behind an internal interface of its own. The library's own retries are off: one rule of Spruit's decides about every retry, also when a download is interrupted. All parts of a file come from the version that was listed. No text of the library or the service gets into Spruit's errors.*

- **Status:** Superseded in part by [0085](0085-how-long-spruit-waits-for-storage.md), [0086](0086-a-program-can-bring-its-own-retry-strategy.md), [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md), [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md), [0133](0133-more-rare-moments-of-a-token.md) and [0146](0146-which-token-a-request-to-storage-goes-out-with.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0011](0011-rust-runtime-and-credentials.md) and [0012](0012-hand-written-avro-decoder.md), where they leave this choice to an experiment against the real service; and [0027](0027-core-packages-take-only-needed-dependencies.md), with one exception for `Apache.Arrow`
- **Issues:** [#20](https://github.com/pcshrosbree/spruit/issues/20) and [#106](https://github.com/pcshrosbree/spruit/issues/106), in part

## Context

The archive reader needs two things from storage: a sorted list of names, page by page and from a given name on, and parts of files. Decisions 0011 and 0012 named the candidates and left the choice open, and [0027](0027-core-packages-take-only-needed-dependencies.md) and [0059](0059-a-hubs-settings-are-plain-data.md) still speak of it as open. Decision 0059 also settled that Spruit makes its own storage client, from an address and a credential of Azure's own type, and that no public name shows the library.

Other rules bear on the choice:

- Every buffer is bounded ([invariant 13](../design/invariants.md)).
- A program can replace the way in which Spruit retries, and each retry is counted. [Decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md) says so for saved progress, and the reader needs the same.
- A file in the archive access tier has to be recognised as such ([Archive mode](../design/reader.md#files-mode)).
- An error of Spruit's holds no secret. [Decision 0043](0043-the-public-error-for-a-refused-capture-file.md) says so for a refused file, and a failed download needs the same.

[A trial against a server of our own](../../spikes/results/storage-libraries.md) compared Microsoft's libraries, `object_store` for Rust, and calls written by hand. It showed what the libraries do, and not what Azure does.

## Decision

1. **The library is `Azure.Storage.Blobs` in .NET and `azure_storage_blob` in Rust.** Only the Event Hubs connector takes it: `Spruit.EventHubs` and `spruit-eventhubs`. `Spruit.Core` and `spruit-core` do not.
2. **It sits behind an internal interface of Spruit's,** which says what the reader needs: list names, and read a part of a file. The interface comes with the first code that uses it.
3. **One rule decides about every retry, and it is Spruit's.** The library's own retries are switched off. Each page of a listing and each part of a file has one budget for all its tries, whatever went wrong: a busy service, a failed connection, or an interrupted download. Spruit asks the rule once for each failure that allows another try, and keeps the answer. If the service says how long to wait, the rule is told. A program that replaces the rule replaces it for all of these.
4. **An interrupted download is resumed where it stopped, if the rule allows it.** Spruit asks for the rest itself, in both languages. The .NET library would do so on its own, even with its retries off. Spruit refuses that request before it goes out, with a policy in the library's pipeline.
5. **One repeated request is not a retry.** If the service answers a token with a demand to sign in, the .NET library may send the request a second time, as part of signing in. Spruit's rule is not asked about that one.
6. **Spruit counts every request that it hands to the network,** the one of point 5 included. That one is counted with the try that it belongs to, whether first or retry. A try that is cancelled while it waits is not a request, and neither is one that Spruit refuses.
7. **All parts of a file come from the version that was listed.** The listing gives each file's ETag, and every download asks for the file only if it still has that one, the first download included. The listing gives the ETag without quotes, and Spruit sends it with them, as HTTP writes it. For a file that was not listed, one download comes first, alone, and gives the ETag for all others. Spruit also compares the ETag of each successful answer before it uses the bytes. If the file has changed, or if the listing or a successful answer has no ETag or an unexpected one, the file counts as one that cannot be read. Bytes of two versions are never put together.
8. **An answer has to hold what was asked for.** Spruit checks the range that each successful answer names. It has to be the one asked for, and may be shorter only where the file ends; any other is an error. If fewer bytes come than the answer names, the download was interrupted, and point 4 holds. More bytes than that are an error.
9. **Each download call to the library fetches one part of a file,** with one request, or two if point 5 applies. Spruit chooses the size. In Rust, each call says so explicitly, since the library's default is many requests at once. In .NET, the bytes go straight into memory of Spruit's; `DownloadContentAsync` is not used, since it allocates more than the part that it reads.
10. **Room in the reader's memory budget is reserved before a request goes out,** for a part of a file and for a page of a listing, with what the library holds for it. It stays reserved over all tries. So that this room has a bound, a page of a listing has a limit on its entries and on its bytes. Reading ahead never takes the room that is needed to finish an earlier part, or to get the next item of another partition ([MERGE-11](../../spec/merge.md)).
11. **Spruit's error says what failed in words of Spruit's own,** because Spruit does not control what stands in a text of the library or the service. It has the kind of failure, and the HTTP status if there was an answer. An error code of the service that Spruit knows becomes a value of Spruit's. The id that the service gave the request is read as a GUID and written anew, or left out if it is not one. Everything else that the library or the service wrote stays out, and the library's error is not given as a cause. The same holds for Spruit's logs and traces, and for what the rule of point 3 is told. What the public error looks like is open ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
12. **Tests hold points 3 to 11 in place,** against a server in the test itself. Each looks at the requests, their ranges and conditions, and at what the rule was asked. Among them:
    - failures of several kinds in one read, on a later page too, with a rule that counts how often it is asked, apart from the requests that go out;
    - a file replaced between the listing and the first download, and between two parts, by one with other bytes;
    - a successful answer with another ETag or none, with another range, with too few bytes, and a page of a listing that is too large;
    - a program that stops reading while more could be fetched, an earlier part that breaks off when later ones fill the memory, and a second partition whose next item is needed then;
    - a made-up secret in each text that a server can send.

    Each of these tests has to fail when what it guards is taken out.

## Consequences

- **`Spruit.EventHubs` brings `Apache.Arrow` with it,** as an indirect dependency: the .NET library needs it [from version 12.30.0 on](https://www.nuget.org/packages/Azure.Storage.Blobs/12.30.0#dependencies-body-tab). Spruit doesn't use it, and no public name shows it. In the trial, a small native program was 0.4 MB larger with 12.30.2 than with 12.29.2. [Decision 0003](0003-licensing.md) asks for a check of its licence. That is Apache-2.0, under which Arrow can be used beside Spruit's MIT packages, and Arrow keeps it. [Decision 0027](0027-core-packages-take-only-needed-dependencies.md) allows a dependency that the function of a core package needs, and a small convenience under conditions. Reading files from storage is such a need, but Arrow is neither. So this record makes one exception to it: `Spruit.EventHubs` may pass on `Apache.Arrow`, as long as `Azure.Storage.Blobs` needs it. [Decision 0036](0036-who-owns-an-events-memory.md) took Arrow out of the Rust crates of the core and the connector. That stays as it is, since the Rust library does not bring it.
- **Few other packages are added.** On .NET 10, the library and what it needs are four packages more than `Azure.Core` alone, which decision 0059 already takes. In Rust it is a few crates more than `azure_core`.
- **Point 4 rests on how the .NET library works inside.** It sends the request for the rest through its pipeline as a new call. If that changes, a test of point 12 notices.
- **An error of Spruit's can say less** than the library's would.
- **Another library later need not change Spruit's public interface,** because the name of this one appears nowhere in it.
- **Reading a file in memory needs none of this,** but a program that only does that takes the packages too, as it does with `Azure.Core`.

## Still open

- **What the rule for retries is by default,** and in what form a program replaces it ([#106](https://github.com/pcshrosbree/spruit/issues/106)).
- **How large a part is, and how many are fetched at once** ([Performance](../design/performance.md#planned-techniques)).
- **Whether the library's own logs and traces are switched off.** A program can listen to them, and point 11 does not cover what stands there.
- **The lowest version of each library** that Spruit asks for. It is chosen when the dependency is added.
- **What only the real service can show:** whether the ETag of a listing, with quotes added, is the one that a download gives, which point 7 needs; the order of names over many pages; and what it answers for a file in the archive tier.

## Alternatives considered

- **Calls of our own on Azure's core libraries.** About 100 lines in each language did what the trial asked for, and in .NET there would be no Arrow and nothing to refuse. But Spruit would own the parsing of the listings, the versions of the service, and the cases of signing in that the library handles.
- **`object_store` in Rust.** It works with several clouds. But [what it returns for a file](https://docs.rs/object_store/0.14.3/object_store/struct.ObjectMeta.html) does not include the access tier, and it reported a file in the archive tier as one that already exists. It did not wait as long as the server asked. It also has a type of its own for credentials, so Azure's would need an adapter.
- **A version of `Azure.Storage.Blobs` before 12.30.0.** There would be no Arrow. But Spruit would stay on an old version, and security fixes may come only with Arrow.
- **Spruit's rule in the place of the library's, and a second one for interrupted downloads.** The trial did that first. Each new request then began with a full budget of its own, and one read with mixed failures sent seven requests where the rule allowed four.
- **To leave retries to the libraries.** Their defaults differ: with a server that was always busy, the .NET library gave up after about 24 seconds and the Rust library after 82. In the read with mixed failures, the .NET library sent eleven requests.

## References

- [The trial's results](../../spikes/results/storage-libraries.md).
- [Telemetry](../design/telemetry.md): how requests and retries are counted.
