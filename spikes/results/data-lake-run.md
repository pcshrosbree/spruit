# Data Lake run: file names under another format, Data Lake Storage Gen2, and four smaller questions

> *One Premium namespace and three storage accounts, 25 December 2026 (UTC). **In a name format that ends with the partition, the `_1`, `_2` of further files of one second stood right before `.avro`,** behind the partition's number. **Into Data Lake Storage Gen2, Capture wrote files with the usual names and the usual schema.** A listing there has folders too, and sorts names in another way. A hub set to `AvroDeflate` wrote files that were not compressed. One hour after its last event, a partition was called empty while its events could still be read.*

What was expected was written down before the run. The tools that made it are not in the repository, and its raw records are not published.

## Several files with the same second, in another format

In the [capture files run](capture-files-run.md#several-files-with-the-same-second), further files of a partition with the same second got `_1`, `_2` and so on behind the name. The default format ends with the second, so we tried two places for other formats: right before `.avro`, or right behind the second. This hub had two partitions and a format that ends with the partition: `{Namespace}/{EventHub}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}_{PartitionId}`.

**The number stood right before `.avro`.** Partition 0's second file of 17:49:51 was `51_0_1.avro`, not `51_1_0.avro`.

- **How we know a file's partition:** from its events alone. Each partition's events carried a mark of their own, and each file with events was read to its end and held one mark.
- **173 of the 262 files with events fit only this place.** The other 89 fit both or had no number: 60 plain names, and 29 of the form `51_1_1.avro`, which reads the same in both ways. Every name fitted at least one of the two places.
- **The numbers** began with 1 behind the plain name. None was left out, the highest was 5, and the events' sequence numbers rose with them.
- **All 2,067,180 accepted events were in the 324 files, each once.** 62 files were empty. The load was 30 seconds as fast as the machine could send.

**A reader that takes the last number of a name for the partition would have been wrong for 173 of these files:** 144 would have gone to a partition that doesn't exist, and 29 to the other one. Those 29 are partition 0's files of the form `51_0_1.avro`, with 229,201 events, and partition 1 exists, so such a reader would not notice. Spruit's design doesn't read names that way: for now it passes over numbered names in such a format, with a warning ([decision 0081](../../docs/decisions/0081-several-capture-files-of-one-second.md)).

## Capture's files in Data Lake Storage Gen2

One hub's Capture wrote to an account with a hierarchical namespace, which is what Data Lake Storage Gen2 is. **Its files had the names of the default format and the same schema as elsewhere.** All 900 accepted events were in them, each once: 6 files had events, and 25 were empty.

Then we put the same small files of our own into that account and into an ordinary one, whose names are only text and which has no folders. We asked both the same, with HTTPS requests in the Blob service's form.

**What was the same:** whole reads, and reads of a part with `If-Match`, with 412 `ConditionNotMet` for another ETag. A file in the archive tier gave 409 `BlobArchived` in both.

**What was different:**

| Question | With a hierarchical namespace | Ordinary account |
| --- | --- | --- |
| Are folders in a listing without a delimiter? | Yes, as blobs of zero bytes | No |
| Order of the names that we tried | `/` before a space, a hyphen and `0`: `a/x`, `a b/x`, `a-b/x`, `a0/x` | By the characters: `a b/x`, `a-b/x`, `a/x`, `a0/x` |
| The prefix `dir` | The files in `dir`, `dir-b` and `dir2`, and these folders and those below them | The same files, no folders |
| The prefix `dir/` | The files and folders below `dir`, but not `dir` itself | The same files, no folders |
| `showonly=files` | Files only | 400 `UnsupportedQueryParameter` |
| Read of a folder's name | 200 with no bytes | 404 `BlobNotFound` |
| Read of a part of it | 416 `InvalidRange` | 404 `BlobNotFound` |

- **How to tell a folder from a file in a listing:** the field `ResourceType` says `directory` or `file`. A folder also had a length of 0 and no content type. In a listing with metadata it had `hdi_isfolder` with the value `true`.
- **A folder can have a file's name.** We made a folder of our own called `25_0.avro`. It was listed and read like any other folder. None of Capture's 38 folders had a name that fits the whole name format.
- **When a new folder shows:** 13 new folders came while we listed about twice a second. 11 were first seen together with their first file and one 0.4 seconds before it. For the last one a listing failed, so we can't tell.
- **The order can matter to a reader that stops early,** or that starts a listing in the middle. Within one partition in the default format, both orders are the same.

### Rights

- **The role Storage Blob Data Reader on the container was enough** to list and to read. An access list on a folder and a file that allowed nobody anything changed nothing for an identity with that role.
- **An identity without a role** got 403 `AuthorizationPermissionMismatch`, as in an ordinary account.

### The other address

We sent five of the requests to `dfs.core.windows.net` instead of `blob.core.windows.net`. A whole read, a read of a part and the properties of a file worked on both accounts, and the listing gave 400 on both. The read of a folder's name gave 200 with a hierarchical namespace, and 404 `PathNotFound` without.

## A hub set to `AvroDeflate`

Capture's encoding can be `Avro` or `AvroDeflate`. Microsoft's [reference](https://learn.microsoft.com/azure/templates/microsoft.eventhub/namespaces/eventhubs) says that the second will be deprecated in a new API version. We made a hub with it, and Azure showed the setting back.

**None of its 37 files was compressed.** Their headers name the codec `null`, with the same schema as the files of the two other hubs that we compared. Half of each event's body was one repeated letter, so there was something to compress: a block of 180 events had 184,320 bytes of bodies and took 237,297 bytes. A file without events had 508 bytes, as elsewhere.

We don't know why. We tried it once, on one Premium namespace, and found no condition for it on Microsoft's pages. We still haven't seen a compressed file from Capture.

## A partition past its retention time

A hub that keeps events for one hour got 60 events within a minute, with the numbers 0 to 59, and then none until the last look. From about 4 minutes after the last one, we looked every two minutes, 48 times. The 49th look, at minute 100, was another one: it belonged to the last test below. `IsEmpty` is a value of `PartitionProperties` in the .NET library `Azure.Messaging.EventHubs`, from the call `GetPartitionPropertiesAsync`; so are the oldest and the newest number:

| Minutes after the last event | `IsEmpty` | A new receiver from the beginning | The oldest and the newest number |
| --- | --- | --- | --- |
| Up to 58 | False | Got the first event | 0 and 59 |
| 60 to 98 | **True** | **Got the first event,** 20 times out of 20 | 0 and 59 |
| 100 | True | Not tried | 59 and 59 |

- **`IsEmpty` didn't mean that nothing could be read,** as in the [renewal run](renewal-run.md#isempty-was-true-while-events-were-left).
- **At minute 100** the library named 59 as the oldest number too. In the [hub run](hub-run.md#when-nothing-is-left) a hub did so when nothing was left. Here we didn't look with a receiver from the beginning any more, so we can't say that the events had gone.
- **A receiver that started after number 59 got the next event,** number 60, right after it was sent. That event is the only one in its Capture file.

## How bringing a file back from the archive tier ends

We copied two Capture files from an earlier run into an ordinary account: one with events, of 28,106 bytes, and one without, of 508. They were put into the archive tier and asked back at once with high priority. **Both could be read 50 minutes after that.** We looked once a minute.

- **Until then** every read gave 409 `BlobArchived`, and the listing showed the tier `Archive` and the status `rehydrate-pending-to-hot`. Listing and properties worked all the time.
- **Afterwards** the tier was `Hot`, the status had gone, and the ETag and the content were the same as before.

Microsoft says that it [might take less than an hour](https://learn.microsoft.com/azure/storage/blobs/archive-rehydrate-overview) with high priority for files under 10 GB, and up to 15 hours with standard priority.

## What a network rule answers

An ordinary account's default was set to refuse, with no exceptions, and set back later.

These are the answers to a listing, and to a read of a file there:

| Identity | Account open | Default set to refuse |
| --- | --- | --- |
| With Storage Blob Data Reader | 200 | 403 `AuthorizationFailure` |
| Without a role | 403 `AuthorizationPermissionMismatch` | 403 `AuthorizationFailure` |

- **So the code tells a network rule from a missing role,** in these requests. The status doesn't.
- **A container that doesn't exist** gave the same two codes, also with the role, which was given on another container.
- **After the rule was set back,** the first requests still got `AuthorizationFailure`. The next ones, 15 seconds later, were answered as before.

## What was run

- **Azure:** one Premium namespace with one processing unit and four hubs with Capture, windows of 60 seconds or 10,485,760 bytes, in West US 2. Three storage accounts there, one of them with a hierarchical namespace.
- **The machine:** a Linux x86-64 virtual machine in the same region. It sent with `Azure.Messaging.EventHubs`, and asked the storage accounts with plain HTTPS requests, without a storage library.
- **A second count:** another reader, an AI model, counted again from the raw records without our results at hand. Its counts of files, events and names agree with ours; for the one new folder that we call unclear it had an answer. It decoded 17 of the files itself; for the others it had our reading of them.

## What this does not show

- Where the number stands in a format with something else behind the second, and what comes after `_5` here, or after `_6` in the default format.
- Other tiers and regions, a high load into Data Lake Storage, or its access lists as the only right.
- When a partition's events are really gone.
- A promise by the service: these are observations of one run.
