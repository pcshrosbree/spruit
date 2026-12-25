# Block size run: how large Capture's blocks get, and what a hub answers over HTTPS to a wrong question

> *One Standard namespace, 25 December 2026 (UTC). **The largest block of a Capture file that we saw had 2,700,306 stored bytes,** three events with bodies of 900,000 bytes. With bodies of 100 or 1,024 bytes, no block had more than about 2.06 million. **The most values in one block were 99,954** (fields and map entries together), with 20 properties on each event. A block often ended where a sent batch ended, but not always. The page also gives a hub's answers over HTTPS to seven wrong questions: some get a 500 rather than a 400 or 404.*

What was expected was written down before the run. The tools that made it are not in the repository, and its raw records are not published.

## The load

An Avro file is made of blocks. A reader that buffers a whole block has to allow for its size. Each of eight cases sent to a partition of its own, so that no block mixes two cases. Capture closed a file after 60 seconds or 100 MiB, whichever came first, and the files were not compressed.

| Case | Body of an event | Properties of an event | Events in a batch | Batches scheduled | Batches accepted | Events accepted |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 1,024 bytes | 2 | 100 | 960 | 960 | 96,000 |
| 2 | 1,024 bytes | 2 | 400 | 240 | 142 | 56,800 |
| 3 | 1,024 bytes | 2 | As many as fit | 107 | 80 | 77,281 |
| 4 | 100 bytes | 20 | As many as fit | 60 | 60 | 122,609 |
| 5 | 100 bytes | 20 | 100 | 1,200 | 1,151 | 115,100 |
| 6 | 250,000 bytes | 2 | 1 | 480 | 382 | 382 |
| 7 | 900,000 bytes | 2 | 1 | 134 | 100 | 100 |
| 8 | 1,024 bytes | 2 | 100, more slowly | 546 | 546 | 54,600 |

- **Case 8 sent about 100 KB a second for 10 minutes,** the others about 250 to 440 KB a second for 4 minutes. These averages use the library's byte count for accepted batches, over the whole time, including the time lost to failures.
- **306 batches were never sent.** For 305 of them the sender failed with an authorisation error, and for one with a communication error; see [below](#senders-refused-after-a-new-role). So cases 2 and 6 sent for about 2 minutes, and cases 3, 5 and 7 for about 3. In cases 2, 5 and 6 the sender then caught up with the batches that were due: in the ten seconds in which its first batch was accepted, it sent about 1,400, 1,600 and 4,100 KB a second, and after that at the planned rate. Their blocks come from fewer events than planned, and a rarer, larger one could have been missed.
- **All 522,872 accepted events were in the 144 files, each once.** 105 files were empty, and 39 held events.

## The largest blocks

"Stored bytes" are a block's data, without the two numbers before it (how many records, how many bytes) and the marker after it. A block's values are the six fields of each of its records and each entry of a record's two maps: 9 for an event with two properties, which has one system property too, and 27 for one with twenty. "Events in it" belongs to the largest block by stored bytes. The most values may come from another block.

| Case | Blocks with events | Stored bytes of the largest | Events in it | Most values in a block |
| --- | --- | --- | --- | --- |
| 1 | 64 | 2,063,250 | 1,834 | 16,515 |
| 2 | 37 | 2,063,250 | 1,834 | 16,515 |
| 3 | 72 | 2,061,416 | 1,834 | 16,515 |
| 4 | 56 | 1,974,882 | 3,652 | 98,658 |
| 5 | 35 | 2,016,529 | 3,701 | 99,954 |
| 6 | 55 | 2,250,918 | 9 | 81 |
| 7 | 45 | 2,700,306 | 3 | 27 |
| 8 | 40 | 2,055,930 | 1,835 | 16,515 |

- **Many small values can cost a program more memory** than their bytes show.
- **In cases 1, 2, 3 and 8, with the same kind of event, the largest blocks were within 7,320 bytes of one another,** though the batches and the rates differed. The slow case had fewer large ones: half of its blocks had up to 1.82 million bytes, against 2.03 million in case 1. That leaves out the last block of each file.
- **The largest block is what we saw, not a bound.** Microsoft's pages don't name one, as far as we know. In an [earlier run](capture-files-run.md#blocks), one with small events had 2,104,611 bytes, more than any with small events here.

## Where a block ends

For each block that has another one after it in its file, we looked whether its last event was also the last one of a sent batch.

| Case | Such blocks | End where a batch ends | End inside a batch |
| --- | --- | --- | --- |
| 1 | 59 | 42 | 17 |
| 2 | 34 | 17 | 17 |
| 3 | 68 | 60 | 8 |
| 4 | 51 | 46 | 5 |
| 5 | 31 | 1 | 30 |
| 8 | 29 | 24 | 5 |

In cases 6 and 7 each batch held one event, so every block with events ends with a batch. **Neither rule holds:** a block isn't always made of whole batches, and it doesn't always cut one. For cases 1, 2, 3 and 5 we had expected that blocks never end with a batch, because in the earlier run none of 30 did.

## Where the first record begins

In the 16 files with events whose bytes we counted here, the header took 490 bytes, and the first record began at byte 495 or 496, counted from 0. Between them stand the block's two numbers. In eight files of the earlier run it began at 493 to 496. Another schema would give another header.

## A hub's answers over HTTPS

We asked a second hub, which never had an event, for a partition's range: its first and last sequence numbers, with [Microsoft's request for it](https://learn.microsoft.com/rest/api/eventhub/get-partition-runtime-metadata), signed in with a policy that may only listen. Each wrong question was asked three times, with good ones around it that were answered with 200, and got the same status and the same kind of body each time.

| What was wrong | Status | Body in brief |
| --- | --- | --- |
| No such consumer group | 404 | Empty |
| No such hub | 401 | `InvalidSignature: The token has an invalid signature.` |
| A partition number that is too high | 400 | `Index was out of range.` |
| A partition that is no number | **500** | `Input string was not in a correct format.` |
| A made-up `api-version` | **500** | A `Fault` document with `InternalServiceFault` |
| An empty `api-version`, or none | 200 | The range, without the last event's offset and time |

- **A 500 can mean a wrong question here.** Both requests, sent again unchanged, got it all three times.
- **"No such hub" can't be told from a missing right in this table:** the token was signed with a key of another hub.
- **An `Error` document holds the status again and the text; the 404 has no body at all.**

### Which role is enough

We wanted to know whether the role Azure Event Hubs Data Receiver on one consumer group alone is enough. This run can't say: the identity that we used also held other rights on the resource group, so its answers don't show what that role allows. Whether a role for one consumer group is enough stays open.

## Senders refused after a new role

An identity was given the role to send to the hub, Azure Event Hubs Data Sender. A program then opened senders in rounds, about 40 seconds apart, until all had worked in two rounds in a row. That was the case 5 minutes and 39 seconds after the role was given, and the load began.

- **Five of the eight senders were refused after that,** with an authorisation error, two of them for 2 minutes and three for 1 minute. The last refusal came 7 minutes and 39 seconds after the role was given. Then all of them could send.
- **Three others sent from the start,** with the same identity, to other partitions of the same hub.

Microsoft says that a new role usually takes a minute or two to take effect, and [in rare cases up to eight minutes](https://learn.microsoft.com/azure/event-hubs/event-hubs-dotnet-standard-getstarted-send). This was within that. What the run adds: a sender that opens, even twice, doesn't show that every other one will.

## What was run

- **Azure:** one Standard namespace with four throughput units and two hubs, one with Capture and eight partitions, and an ordinary storage account, in West US 2. The Kafka endpoint was on and wasn't used.
- **The sender:** a Linux x86-64 workstation, not in Azure, with `Azure.Messaging.EventHubs`. The library's own retries were off.
- **A second count:** another reader, an AI model, counted again from the raw records without our results at hand. It decoded the 72 files of cases 2, 4, 5 and 7 itself, with 294,609 events; for the other cases it had only our reading of the files. It found the same batches, blocks, values and answers.

## What this does not show

- Other tiers, regions and window sizes, compressed files, or a higher load.
- How Capture decides where a block ends, or a largest block that it promises.
- Events with more than 20 properties, or with large ones.
- What a hub with events answers to the same wrong questions.
- A promise by the service: these are observations of one run.
