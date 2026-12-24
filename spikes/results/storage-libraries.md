# Libraries for reading files from storage

> *One sitting, 24 December 2026, against a small server of our own and not against Azure. Microsoft's storage libraries for .NET and Rust offer what the reader needs: listings in pages, and parts of files. Two of their habits need care. The .NET library resumes an interrupted download by itself, even with retries off; we found a way to refuse that. The Rust library fetches many parts at once by default; a setting limits it to one.*

The question was which library should read Capture's files, or whether two calls of our own would do. [Decision 0072](../../docs/decisions/0072-the-storage-library.md) uses the answers. The programs that made these runs are not in the repository, so the figures cannot be reproduced from it alone.

## The candidates

| | Microsoft's library | Another library | Calls of our own |
| --- | --- | --- | --- |
| .NET 10 | `Azure.Storage.Blobs` 12.30.2 | none | 120 lines on `Azure.Core` 1.65.1 |
| Rust | `azure_storage_blob` 1.1.0 | `object_store` 0.14.3 | 97 lines on `azure_core` 1.1.0 |

The calls of our own list a container and read a part of a file, and no more.

## How they behave

Each candidate went through 22 situations: with its default way to retry, with retries off, and with a rule of ours in the place of the library's. For `object_store` we set the limit and the delays of its own retries instead. All of it was run twice. The server counted the requests, so a retry that a library hides was counted too. A normal read was for 64 KiB. Where a situation ended with one successful read, its bytes were compared with the ones expected, and all were right.

| Situation | .NET, Microsoft | .NET, own | Rust, Microsoft | Rust, `object_store` | Rust, own |
| --- | --- | --- | --- | --- | --- |
| List two pages, from a given name on | yes | yes | yes | begins after that name; the call that we used gives files, not pages | yes |
| The listing gives the access tier | yes | yes | yes | no | yes |
| Read a file in the archive tier | `BlobArchived` | `BlobArchived` | `BlobArchived` | "already exists" | `BlobArchived` |
| The file has changed, and the read asks for the old one | refused | refused | refused | refused | refused |
| The file is gone | not found | not found | not found | not found | not found |
| The server is always busy, default retries | 6 requests, 23 to 24 s | 4 requests, 5 to 6 s | 9 requests, 82 s | 11 requests, 3 to 5 s | 9 requests, 82 s |
| The same with retries off | 1 request | 1 request | 1 request | 1 request | 1 request |
| The same with a rule of ours in place of the library's | asked each time | asked each time | asked each time | not tried; we set its limit and its delays | asked each time |
| The server asks to wait 2 seconds | waits | waits | waits | tries again sooner | waits |
| The server refuses the token and demands to sign in | 2 requests, also with retries off | 1 request | 1 request | 1 request | 1 request |

A read that the server had stalled could be cancelled with every candidate, and the server saw the client go away. That `object_store` gives no access tier follows from [its type for a listed file](https://docs.rs/object_store/0.14.3/object_store/struct.ObjectMeta.html), which has no field for it.

### An interrupted download

The server closed the connection halfway through the part that was asked for.

| | With default retries | With retries off |
| --- | --- | --- |
| .NET, Microsoft | The library asks for the rest, up to five times | The same |
| Rust, Microsoft | An error | An error |
| Rust, `object_store` | The library asks for the rest | An error |
| Our own calls, both languages | An error | An error |

- **The .NET library asks for the rest only if the file is still the same,** by its ETag. But neither the retry setting nor a rule of ours in its place was asked. `DownloadContentAsync` did the same.
- **`object_store` asks for the rest without such a condition.** When the file had changed in between, the read ended with an error.
- **A policy of ours can refuse the .NET library's request.** The library sends it through its pipeline as a new call, so a policy for each call sees it. We tried that with `DownloadStreamingAsync`, and the library gave our error to the reader.

### All tries in one place

Then we switched the retries of both of Microsoft's libraries off, refused the .NET library's own request, and wrote one loop around each call. It allowed three further tries for each page of a listing and each part of a file, whatever had gone wrong, and it asked for the rest of an interrupted download itself.

**One situation mixes failures:** the first download breaks off halfway, the next request finds the server busy, and so on in turn. The number of requests shows whether all tries share one limit:

| | .NET, Microsoft | Rust, Microsoft |
| --- | --- | --- |
| The library alone, default retries | 11 | 1, an error |
| A rule of ours in place of the library's, and a second one for interrupted downloads | 7 | 7 |
| One loop around the call | 4 | 4 |

The loop ran in 21 of the 22 situations in both languages. The stalled read is the other one: in Rust, it used the library's own call. In 19 of the 21, the server gave the same answers in the same order to both languages. In one of the others, the .NET library sent its second request to sign in. In the last, the server was always busy and the program was to give up early. In .NET it was to do so after 300 ms, but all four tries had failed before that. In Rust it did so after 150 ms, when the server had seen one or two tries. Some more results of the loop:

- A file that changed during an interrupted download, or between two parts, was refused in both languages. The changed file had other bytes.
- A first successful answer without an ETag ended the read with an error. We did not try a later answer without one, or with another one.
- When the server asked to wait 2 seconds, the loop waited.

## Memory

**When nobody reads.** A program opened a file of 256 MiB, took the first piece, and then waited for two seconds. The first piece was 4 MiB with Microsoft's Rust library, about 8 KiB with the other two in Rust, and 1 KiB in .NET. In Rust, an allocator that counts gave the most memory in use at any moment beyond what was in use before the download.

| | Sent by the server | Most additional memory in use |
| --- | --- | --- |
| .NET, Microsoft and own | 2.5 to 2.6 MiB | not measured |
| Rust, Microsoft, default settings | 64 MiB in 16 requests | 68 MiB |
| Rust, Microsoft, `parallel` set to 1 | 4 MiB in 1 request | 5 MiB |
| Rust, `object_store` and own | 2.5 MiB | less than 0.1 MiB |

By default, the Rust library splits a download into parts of 4 MiB. How many it fetches at once depends on the number of processors, but is at least 8 and at most 96, as [its source](https://docs.rs/crate/azure_storage_blob/1.1.0/source/src/partitioned_transfer/defaults.rs) says. The server saw at most 11 at the same time.

**What one read allocates,** besides the memory that the caller hands over. Each number is the mean of 200 reads, after 50 for warm-up. The test was run twice, and a range gives both results. For Microsoft's Rust library we used `download_into`, with one request for the part. The loop above used `download`, and what that allocates was not measured.

| Part of a file | .NET, Microsoft | .NET, own | .NET, `DownloadContentAsync` | Rust, Microsoft | Rust, `object_store` | Rust, own |
| --- | --- | --- | --- | --- | --- | --- |
| 64 KiB | 13 kB | 8 to 9 kB | 80 to 81 kB | 167 to 207 kB | 110 to 190 kB | 142 to 145 kB |
| 1 MiB | 15 to 16 kB | 11 to 12 kB | 2.0 MB | 0.8 MB | 0.7 to 0.8 MB | 0.7 to 0.9 MB |
| 4 MiB | 34 to 36 kB | 24 kB | 8.4 MB | 4.3 to 4.9 MB | 3.8 to 4.6 MB | 3.7 to 4.0 MB |

In Rust, our own calls allocated nearly as much as Microsoft's library. Which layer allocates it was not measured.

## Error texts

We also looked at the texts of errors. Spruit does not control what the libraries or the service put there, so decision 0072 keeps that text out of Spruit's errors.

## What the .NET candidates bring along

Small programs that list a container and read a part of a file, compiled with native AOT for Linux. The packages are those beyond what an empty program needs.

| | Packages | Size of the program | Warnings about trimming and AOT |
| --- | --- | --- | --- |
| An empty program | 0 | 1.1 MB | 0 |
| Our own calls | 16 | 7.0 MB | 0 |
| `Azure.Storage.Blobs` 12.29.2 | 19 | 8.9 MB | 0 |
| `Azure.Storage.Blobs` 12.30.2 | 20 | 9.3 MB | 0 |

The three programs with a candidate listed the expected number of files, and the one byte of the download that they printed was right. The package that 12.30.2 adds is `Apache.Arrow` 22.1.0, which the library [needs from 12.30.0 on](https://www.nuget.org/packages/Azure.Storage.Blobs/12.30.0#dependencies-body-tab). It is for a second format in which storage can list files. The documentation in the package says that the default is XML for now, and that this may change. None of the Rust candidates brings Arrow.

## What was run

- **The server** ran on the same machine as the programs. It answers as we read the [documentation of the storage service](https://learn.microsoft.com/rest/api/storageservices/blob-service-rest-api), and misbehaves on request.
- **The credential** was made up. The programs of Microsoft's libraries and of our own calls used `https` addresses, as a real program does, and a replaced transport passed the requests to the server without TLS.
- **The machine:** Linux, 16 processors available to the programs.

## What this does not show

- **What Azure does.** One question for it: storage's listings give an ETag without quotes. Given a tag in that form, which we wrote into the program, Microsoft's libraries sent it on as it was. Our server accepted both forms. Does the service, and is the tag with quotes the one that a download gives?
- The order of names over many pages, a real file in the archive tier, and speed.
- Signing in with a real credential, or to an account in another tenant.
- .NET 11, Windows and macOS.
