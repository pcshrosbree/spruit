# Capture files run: many files in one second, files that come late, and storage's answers

> *One Premium namespace with Capture's smallest limits, 25 December 2026 (UTC). **When several files of a partition had the same second in their names, Capture gave the further ones the endings `_1`, `_2` and so on,** which its name format doesn't mention. At most seven files of one partition shared a second. **Under a high load, files were first listed up to 6 minutes and 9 seconds after their last event.** All 7,534,931 events that the two hubs accepted were in the files, each once. The page also gives Blob Storage's answers for files that are archived, replaced, deleted or forbidden.*

What was expected was written down before the run. The tools that made it are not in the repository, and its raw records are not published.

## The two hubs

Capture collects a partition's events for a **window** of time and writes them into one file. It closes the window when a time or a size is reached, whichever comes first. On both hubs that was 60 seconds or 10,485,760 bytes, and Capture also wrote files for windows without events.

| | The high-load hub | The low-load hub |
| --- | --- | --- |
| Partitions | 2 | 1 |
| Name format | The default: `{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}` | `{Second}/{Minute}/{Hour}/{Day}/{Month}/{Year}/{PartitionId}/{EventHub}/{Namespace}` |
| Load | On each partition: 90 seconds as fast as one machine could send both, then 100 events a second for 5 minutes, then nothing | 3 events a second for 10 minutes, nothing for about 130 seconds, then one event of a single byte |
| Files | 981, of them 24 without events | 20, of them 8 without events |

All events but the last one had bodies of 1,024 bytes. In the 90 seconds, the bodies came to about 45 MB a second on one partition and 40 on the other.

A program listed both containers every half second. It downloaded 999 files when they were first listed, and once more at the end. The last listing of each container added one empty file, which was downloaded once.

## Several files with the same second

Five files of one partition had names that differed only at the end: `25.avro`, `25_1.avro`, `25_2.avro`, `25_3.avro` and `25_4.avro`.

| Partition of the high-load hub | Seconds with a file | Seconds with several | Files in those | Most in one second |
| --- | --- | --- | --- | --- |
| 0 | 107 | 89 | 505 | 7 |
| 1 | 107 | 89 | 440 | 6 |

- **The first file of a second always had the plain name.** The numbers after it had no leading zero, and none was left out.
- **The order held here:** within a second, sequence numbers rose with the endings. The listings gave each partition's files with events in the order of their sequence numbers.
- **It may not hold from an eleventh file on.** A listing sorts names by their characters. If Capture went on counting in the same way, `25_10.avro` would come before `25_2.avro`. We saw no such file.
- **A program that takes only names that match the format would leave out these files,** and the events in them. Microsoft's [description of the names](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview#how-event-hubs-capture-works) doesn't mention an ending.
- **Not tested:** where the ending goes when the format doesn't end with the second. On the low-load hub, no two names stood for the same time.

## Files that come late

We call a file "closed by size" if it has at least 10,485,760 bytes, and "closed by time" if it is smaller. There was a clear distance between the two: the smallest of the first kind had 10,486,382 bytes, the largest of the second 8,874,279.

| Files with events | How many | From the last event to the first listing: smallest | Median | Largest |
| --- | --- | --- | --- | --- |
| Closed by size | 947 | 0.8 s | 176 s | 369 s |
| Closed by time, high-load hub | 10 | 45 s | 149 s | 311 s |
| Closed by time, low-load hub | 12 | 2.2 s | 2.3 s | 58 s |

- **The delay generally grew during the 90 seconds,** from about one second to 369 on one partition and to 325 on the other. In the quiet minutes afterwards it became smaller. New files closed by size were listed at about 11 MB a second for each partition, against the 45 and 40 MB of bodies that were sent. That fits files waiting in a queue, but we can't see one.
- **The 58 seconds** belong to the single event. Its window had begun about three seconds before it.
- **The times come from different clocks:** the hub's for the event, the machine's for the listing. The listings were about half a second apart. The delays also hold the wait for the next listing and the time that it took.
- **We saw nothing out of order and nothing unfinished.** In 4,137 listings, no file came before an earlier one of its partition. All 999 files that were downloaded twice had the same content both times. None changed its length or its ETag, the value that names a blob's state, from one listing to another.

## Where a window ends

- **No event was lost, and none was in two files.** Within each partition, the numbers rose by one, inside the files and from each file to the next.
- **A file's last event can be later than the time in the next file's name,** because a name leaves out the part of the second. In 202 pairs of neighbouring files with different seconds in their names, and with an event in the first file, it was later by 0.951 seconds at most. With the 767 pairs that share a second, put in order by their endings, the most was 0.999 seconds. In eight files closed by size in earlier runs, it was between 0.196 and 0.772 seconds. None of these is a bound.
- **All 947 windows closed by size ended between two events with the same enqueued time,** to the millisecond. So events of one enqueued time can lie in two files.
- **No event was earlier than the second in its own file's name.** That holds for all 969 files with events. It was counted with the [block size run](block-size-run.md), and a second time by another reader, an AI model.
- **After a file closed by time, the next name was always exactly 60 seconds later.** That holds for all 51 that had a next file; 29 of them were empty.
- **One expectation was wrong as we had written it:** that the next file's name is the second of the last event before it, or of the first one after it. It failed in 8 of the 206 pairs that could show it. We left out 767 pairs whose names share a second, and 25 without an event to compare. Each of the eight has an empty file on one side, and its names are 60 seconds apart.

## Files without events

All 32 had 508 bytes, on both hubs. The two that we opened held the header and one block of no records. The smallest file with events, which held the event of one byte, had 574 bytes. [Spike A](spike-a.md#blob-names-and-windows) had seen one empty file, also of 508 bytes. The header holds the schema, so another schema could give another size.

## Blocks

An Avro file is made of blocks. We kept five whole files from the 90 seconds, with six blocks each and no compression. 18 of these 30 blocks held 1,557 or 1,558 events, with about 2.06 million stored bytes. The events had been sent in batches of 841 or 842, and none of the 30 blocks ended where a batch ended. So a block can hold parts of batches. The largest block that we saw had 2,104,611 stored bytes, in a file from the quieter minutes.

## Name formats

We asked Azure to check four formats, with a validation and with a preview (`what-if`): the default; one without `{Second}`; all nine parts in another order; and one with a fixed text in it. It accepted all four, both times. Microsoft says that all nine parts are [mandatory](https://learn.microsoft.com/azure/templates/microsoft.eventhub/namespaces/eventhubs#property-values). **A check that passes isn't a deployment:** only the formats of the two hubs were deployed.

## Storage's answers

Asked with plain HTTPS requests, signed in with Microsoft Entra ID, on an ordinary Blob Storage account. The files were copies in a container of their own, not Capture's output. `If-Match` is a request header with an ETag: the request is to succeed only if the file still has that one.

| Case | Request | Status and code |
| --- | --- | --- |
| In the archive tier | Read, whole or in part | 409 `BlobArchived` |
| Being brought back: at once, and 54 seconds after asking for it | Read | 409 `BlobArchived`. The listing shows the status `rehydrate-pending-to-hot` |
| No role, or a role on another container only | Read or list | 403 `AuthorizationPermissionMismatch` |
| The same, in a container that doesn't exist | Read or list | 403 `AuthorizationPermissionMismatch` |
| A made-up token, or one for another service | Read | 401 `InvalidAuthenticationInfo` |
| Replaced since the listing | Read with `If-Match` and the old ETag | 412 `ConditionNotMet` |
| The same | Read without `If-Match` | 200, with the new file's ETag |
| Replaced between two parts of a read | Read the second part with `If-Match` and the old ETag | 412 `ConditionNotMet` |
| The same | Read the second part without `If-Match` | 206, with the new file's ETag. **The two parts are then from different files** |
| Deleted since the listing, or between two parts | Read, with or without `If-Match` | 404 `BlobNotFound` |
| A range that goes past the end | Read | 206, with what there is |
| A range that begins at the end or after it | Read | 416 `InvalidRange` |
| A file of 0 bytes | Read, whole | 200 |
| The same | Read a range from its first byte | 416 `InvalidRange` |

- **Without the right to read a container, the 403 doesn't tell whether it exists.**
- **The ETag in a listing has no quotation marks, the one of a download has.** `If-Match` took it both ways.
- **Archiving a file didn't change its ETag.** The listing names the tier.
- **Order of names:** 17 names came sorted by their UTF-16 units, also over several pages. A listing that was asked to start from a name that exists included it.
- **With deleted files and versions kept,** the replaced and deleted files answered in the same way.

## What was run

- **Azure:** one Premium namespace with one processing unit, and an ordinary storage account, in West US 2. The Kafka endpoint was on, as Azure sets it for this tier, and wasn't used.
- **The machine:** one Linux virtual machine with 4 cores in the same region. It sent, listed and downloaded.
- **A second count:** another reader, an AI model, counted again from the raw records without our results at hand. It found the same events, names, order, sizes and answers. The 0.999 seconds and the 51 pairs are from that count; ours had left out some of these pairs.

## What this does not show

- Other tiers, regions and limits, or a high load over a longer time.
- What Capture does from the eleventh file of a second on.
- Whether files closed by size can be late without such a load.
- What Data Lake Storage answers.
- A refusal by the storage account's network rules, and the end of bringing a file back.
- What happened between two listings.
- A promise by the service: these are observations of one run.
