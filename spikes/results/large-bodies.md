# Large and small events on Standard, with one throughput unit and with four

> *One sitting, 23 December 2026, on the Standard tier. **With four throughput units instead of one, one live reader was about three times as fast.** Reading Capture's files was 24 to 29 times as fast as reading live with one unit, and
> 8 to 9 times with four. For events of 900,000 bytes the evidence points strongly to the units. For events of 1,024 bytes the cause is open, because the reader's batch size changed as well.*

[Spike B](spike-b.md) had found a live receiver on Standard to be slow, and could not say why: its hub had one throughput unit and one partition. This run used two namespaces, one with 1 unit and one with 4. It also added events close to
Standard's limit of 1 MB. It decides nothing for Spruit. Of the tools that made these runs, only the [load generator](../load-generator/README.md) is in the repository so far, and the reports they wrote are not published.

## Results

Every load was accepted whole, and Capture held every event. All 24 measured runs were complete, and all 12 pairs of a live run and a Capture run agreed: the same events, with the same checksums. Each speed is the median of three runs, and each ratio is that of the two medians. The live reader was at the largest prefetch count that we tried on every hub; if a larger one is faster, the ratios are lower ([tuning](#tuning-the-receiver)).

| Events | Units | Live, events/s | Capture's files, events/s | Capture / live |
| --- | --- | --- | --- | --- |
| 900,000 bytes | 1 | 1.62 | 47.0 | 29.0 |
| 900,000 bytes | 4 | 5.02 | 46.5 | 9.3 |
| 1,024 bytes | 1 | 1,130 | 26,823 | 23.7 |
| 1,024 bytes | 4 | 3,397 | 27,929 | 8.2 |

**The live runs varied,** by up to a factor of 1.9 between the three runs on one hub:

| Events | Units | Live, events/s, runs 1 to 3 | Capture's files, events/s, runs 1 to 3 |
| --- | --- | --- | --- |
| 900,000 bytes | 1 | 1.34, 1.62, 1.72 | 47.0, 44.0, 49.8 |
| 900,000 bytes | 4 | 6.70, 5.02, 4.03 | 43.3, 46.5, 48.3 |
| 1,024 bytes | 1 | 1,130, 1,015, 1,950 | 26,823, 29,541, 26,514 |
| 1,024 bytes | 4 | 2,626, 3,691, 3,397 | 27,929, 32,074, 27,674 |

Events did not arrive evenly either. In the third run on large events with one unit, 9 of the 37 whole 10-second stretches, warm-up included, brought no batch to the reader. And in the first run on small events with four units, 131,902 of the 250,000 events came in the first 10 seconds.

### What limited the live reader

How to read this was fixed before the first event was sent, for each size alone: if the live median with four units is at least twice the median with one, the units limit the reader.

| Events | 4 units against 1 | By that rule |
| --- | --- | --- |
| 900,000 bytes | 3.10 times as fast | The units limit it |
| 1,024 bytes | 3.01 times as fast | The units limit it |

- **For large events the evidence for the units is strong.** Both hubs were read with the same settings. The slowest run with four units was more than twice as fast as the fastest run with one. In the tuning, four units were 2.6 to 2.8 times as fast at each of the three settings.
- **For small events the cause is open.** The tuning chose batches of 100 events with one unit and of 1,000 with four, so two things changed. At the setting used with one unit, the two tuning medians were almost identical: 1,785 events a second with one unit and 1,786 with four. At the other seven
  settings, four units were 1.8 to 20 times as fast. The slowest run with four units was 1.35 times as fast as the fastest with one.
- **Azure counted throttled requests.** Across the three live reads of each hub, warm-up included, there were 84 for large and 45 for small events with one unit, and 16 and 11 with four. Nothing was sent to the hubs then. The count doesn't say which limit was met, or how much time it cost.
- **This was one sitting.** There was one namespace for each number of units, and those with four units were read last.

### Bytes, as Azure counts them

MB here is a million bytes. Azure's metrics count more than the body. `OutgoingBytes` divided by `OutgoingMessages`, over the whole sitting, gives 900,276 bytes for a large event and 1,307 for a small one. The last column is an estimate: the live median times that size.

| Events | Units | Event bodies, MB/s | As Azure counts, MB/s |
| --- | --- | --- | --- |
| 900,000 bytes | 1 | 1.46 | 1.46 |
| 900,000 bytes | 4 | 4.52 | 4.52 |
| 1,024 bytes | 1 | 1.16 | 1.48 |
| 1,024 bytes | 4 | 3.48 | 4.44 |

- **Counted this way, both sizes read about equally fast.** A small event spends more of the bytes on what surrounds its body.
- **One unit:** [Microsoft documents](https://learn.microsoft.com/azure/event-hubs/event-hubs-scalability#throughput-units) up to 2 MB or 4,096 events a second for reading. The medians stayed below both. In the busiest minute of the measured runs, the hub with large events sent 2.5 MB/s.
- **Four units:** about 4.5 MB/s from one partition. For planning, [Microsoft gives](https://learn.microsoft.com/azure/event-hubs/event-hubs-scalability#partitions) about 2 MB/s for a partition on Standard, as a starting point to be checked with load tests. Why this partition gave more is not known.

**How these counts were put together.** We asked Azure for five sets of figures at a time: each namespace's totals, each namespace's figures by hub, and the storage account's. In each of nine tries, some of the five failed with an error. So the newest good answer to each question was used, all asked at least 10 minutes after the last run. As a check, the two hubs' events and bytes add up
exactly to their namespace's totals.

### Reading Capture's files

The units made no clear difference here. In bytes of event bodies, the reader reached about 42 MB/s for large events and 27 to 29 MB/s for small ones.

The measured files of two hubs were also downloaded without decoding them, three times each way. Here the rates count whole files:

| Files | Reader, median | Download, one connection | Download, eight connections |
| --- | --- | --- | --- |
| Large events, 1 unit | 42 MB/s | 41 to 51 MB/s | 266 to 284 MB/s |
| Small events, 4 units | 37 MB/s | 39 to 56 MB/s | 233 to 259 MB/s |

The reader uses one connection, and downloads one file while it decodes another. So the download probably limits it, as in spike B, but how its time was split was not measured.

For small events it allocated 1,248 bytes of managed memory per event, against 8,971 and 10,224 for the live receiver with one and four units. [Spike B](spike-b.md#speed-in-bytes-and-memory) says how that is counted. With so few events, what is allocated once weighs more in each.

## What was run

- **The hubs.** Two Standard namespaces, with 1 and 4 throughput units. Each had one hub for large and one for small events, with one partition each and Capture on. While one hub was read, nothing ran on the other.
- **The loads.** 600 large and 250,000 small events for each namespace, made from the same seeds: 1 for the large and 2 for the small ones, each from index 0.
- **The measured part.** Each run read its partition from the start. The first Capture file was warm-up: 117 large or 79,227 small events. That left 483 large or 170,773 small events to measure. The live reader may have fetched some of these during the warm-up; the reader of Capture's files had not. With so few events that weighs more than in spike B.
- **The order.** Receiver, then Capture, three times on each hub, from 21:27 to 22:11 UTC: first both hubs with one unit, then both with four.
- **The readers** were those of [spike B](spike-b.md#what-was-run): `PartitionReceiver` from `Azure.Messaging.EventHubs` 5.12.2, and a simple reader of Capture's files. A sample of what the second one decoded was decoded again with Apache.Avro, without differences.
- **The machine.** One `Standard_D4as_v6` virtual machine with 4 processors in the hubs' Azure region, with Ubuntu 24.04 and .NET 11.0.1.

### Tuning the receiver

Each setting was tried three times on each hub, in a shuffled order, over 90 measured events for large events and 30,000 for small ones. The setting with the highest median was used for that hub's runs. The tables give the medians in events per second.

| Large events: prefetch count | Batch size | 1 unit | 4 units |
| --- | --- | --- | --- |
| 1 | 100 | 1.57 | 4.36 |
| 3 | 100 | 1.67 | 4.73 |
| 9 | 100 | **1.87** | **4.95** |

| Small events: prefetch count | Batch size | 1 unit | 4 units |
| --- | --- | --- | --- |
| 100 | 100 | 873 | 3,090 |
| 100 | 1000 | 1,431 | 3,079 |
| 300 | 100 | 1,109 | 2,140 |
| 300 | 1000 | 1,005 | 12,775 |
| 1000 | 100 | 1,074 | 1,974 |
| 1000 | 1000 | 1,170 | 2,337 |
| 3000 | 100 | **1,785** | 1,786 |
| 3000 | 1000 | 763 | **14,905** |

- **On every hub the best prefetch count was the largest one tried.** With four units and small events, the best batch size was the largest one too. Larger ones might be faster. The SDK's default of 300 was not tried for large events, because it would fetch half of the hub's events ahead.
- **The trials for small events varied widely with four units.** Eight of the 24 ran at 12,775 to 19,202 events a second, and the other 16 at 997 to 3,102. The eight fast ones lasted only 1.6 to 2.3 seconds, so they may show a short burst and not a speed that lasts. The measured runs took 46 to 65 seconds and were far slower.

## What this does not show

- Many partitions, or several readers, at once.
- Other sizes of events, other numbers of units, and other tiers.
- Larger prefetch counts than those tried.
- Spruit's own readers, which do not exist yet.
