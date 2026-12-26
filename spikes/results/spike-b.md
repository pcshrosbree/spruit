# Spike B results: Capture blobs against a tuned receiver

> *One sitting, 22 December 2026. On one partition of a Premium hub, reading Capture blobs with decoding was **1.895 times** as fast as a tuned receiver
> from the official Event Hubs SDK. The rule published before measuring said that below 2 means stop. The maintainer withdrew that rule after seeing the
> Premium figures: see [decision 0034](../../docs/decisions/0034-spike-b-does-not-decide-whether-to-build.md). On Standard, measured for comparison only, the
> ratio was 24.996.*

The question, the pass mark, the receiver's settings to try and the way to work out the ratio were published on
[issue #11](https://github.com/pcshrosbree/spruit/issues/11) before the first run. Of the tools that made these runs, only the
[load generator](../load-generator/README.md) is in the repository so far, and the reports they wrote are not published.

## Results

All twelve measured runs were complete, and all six pairs passed the checks that the rule asks for: in each pair, both runs read the same checked load and the
same range, with the same number of events, the same checksum over the fields that both paths must give, the same warm-up and the same measured events. Events per
second are rounded here; the ratios were worked out from the full figures.

### Premium, which the rule used

| Pair | Receiver, events/s | Capture blobs, events/s | Ratio |
| --- | --- | --- | --- |
| 1 | 20,954 | 39,716 | 1.895 |
| 2 | 21,267 | 41,131 | 1.934 |
| 3 | 19,403 | 39,372 | 2.029 |
| **Medians** | **20,954** | **39,716** | **1.895** |

- **By the published rule, this means stop.** 5 or more meant go, below 2 meant stop, and anything between was for the maintainers to decide.
- **The three pairs don't all fall in the same band.** The third is just above 2. The rule said that the ratio of the medians decides.
- **The receiver's best batch size, 1000, was the largest tried.** A larger one might make the receiver faster. That could only lower the ratio.

### Standard, for comparison only

| Pair | Receiver, events/s | Capture blobs, events/s | Ratio |
| --- | --- | --- | --- |
| 1 | 1,139 | 28,155 | 24.727 |
| 2 | 1,140 | 28,487 | 24.996 |
| 3 | 1,145 | 29,508 | 25.760 |
| **Medians** | **1,140** | **28,487** | **24.996** |

**Why Standard's receiver was so slow was not investigated.** It received about 1.17 MB of event bodies a second. One throughput unit is documented to allow
2 MB or 4,096 events a second. What the hub counts against that limit was not measured, so whether the limit played a part is not known. One of the 24 tuning trials on Standard ran at 19,646 events a second; the other
23 ran at 663 to 1,414. So this ratio is no promise for other Standard hubs. A later run
[looked at the throughput units](large-bodies.md#what-limited-the-live-reader).

### Speed in bytes, and memory

These are the medians of the three runs. MB/s counts event bodies only, in millions of bytes. The memory is all the managed memory that the
process allocated in the measured part, as .NET's garbage collector counts it, divided by the events.

| Hub | Path | MB/s | Bytes allocated per event |
| --- | --- | --- | --- |
| Premium | Receiver | 21.46 | 9,244 |
| Premium | Capture blobs | 40.67 | 238 |
| Standard | Receiver | 1.17 | 8,996 |
| Standard | Capture blobs | 29.17 | 519 |

Standard's Capture runs measured fewer events, so what is allocated once, whatever the number of events, weighs more in each.

## What was run

- **The load.** 2,000,000 events on Premium and 500,000 on Standard, made from a fixed seed. Each had a body of 1,024 bytes and went to one partition. Every
  event was accepted, and Capture held every one.
- **The measured part.** Each run read the whole partition from its start. The first 79,168 events, which are exactly the first Capture blob, were warm-up. That left
  1,920,832 measured events on Premium and 420,832 on Standard.
- **Finding the warm-up.** Before the receiver was tuned, the Capture reader made three trial reads on each hub. With warm-ups of 50,000 and 100,000 events it
  stopped, because each ended inside a blob; the second stop named 79,168 as the boundary. The third read was complete, and showed that Capture held the whole range. It ran at
  39,534 events a second on Premium and 28,822 on Standard. None of these reads counts in either ratio.
- **The receiver.** `PartitionReceiver` from `Azure.Messaging.EventHubs` 5.12.2.
- **The Capture reader.** A simple program written for this spike. It downloads each blob whole, and downloads the next while it
  decodes the current one. Its decoder reads the Capture schema directly. In each Capture run, a sample of the measured events was decoded again
  with Apache.Avro 1.12.1, outside the measured time: 262,909 events on Premium and 104,617 on Standard. There were no differences.
- **The order.** Receiver, then Capture, three times: first on Premium, then on Standard. The runs were made from 22:52 to 23:25 UTC.
- **The hubs.** Premium with one processing unit, and Standard with one throughput unit. Each had one hub with one partition, and Capture on.
- **The machine.** One `Standard_D4as_v6` virtual machine with 4 processors, in the same Azure region as both hubs and the storage account, with Ubuntu 24.04
  and .NET 11.0.1.

### The commands

These are the main options of the tool, `Spruit.Spikes.Throughput`. The options for the connection, sign-in and files are left out.

| Step | On Premium | On Standard |
| --- | --- | --- |
| Load | `loadgen --seed 1 --count 2000000` | `loadgen --seed 2 --count 500000` |
| Receiver | `receive --from 0 --to 1999999 --warmup-events 79168 --prefetch-count 1000 --batch-size 1000 --wait 1` | `receive --from 0 --to 499999 --warmup-events 79168 --prefetch-count 300 --batch-size 100 --wait 1` |
| Capture | `archive --from 0 --to 1999999 --warmup-events 79168` | `archive --from 0 --to 499999 --warmup-events 79168` |

The tool was built from its commit `9e84518f`, which is not published yet.

### Tuning the receiver

Each setting was tried three times on each hub, in a shuffled order, with 30,000 measured events each time.
[Issue #11](https://github.com/pcshrosbree/spruit/issues/11#issuecomment-7925032548) gives the rest of the plan for these trials, fixed before they ran. The setting with the highest median was used for that
hub's measured runs. The table gives the medians in events per second:

| Prefetch count | Batch size | Premium | Standard |
| --- | --- | --- | --- |
| 100 | 100 | 2,858 | 782 |
| 100 | 1000 | 2,929 | 783 |
| 300 | 100 | 15,258 | **1,150** |
| 300 | 1000 | 9,287 | 953 |
| 1000 | 100 | 21,983 | 789 |
| 1000 | 1000 | **27,396** | 1,049 |
| 3000 | 100 | 21,056 | 809 |
| 3000 | 1000 | 26,910 | 975 |

**The trials varied widely.** With the setting chosen on Premium they ran at 42,969, 27,396 and 23,986 events a second. The fastest of these is faster than any of the
Capture runs, but it covers 30,000 events. The measured receiver runs, of 1,920,832 events, were all slower than the slowest of the three. Why was not
investigated.

## What limited the Capture reader

> *This test was added after the Premium result was known. It is not part of the comparison, and it changes no figure above.*

The 25 blobs that hold Premium's measured events (2.55 GB) were downloaded again on the same machine, and not decoded. This was done in two ways, in turn, three
times:

| | 1 | 2 | 3 |
| --- | --- | --- | --- |
| One connection, one whole blob after another | 47.3 s | 45.7 s | 45.1 s |
| Eight connections, in pieces of 8 MiB | 7.2 s | 7.3 s | 7.0 s |

The three measured Capture runs on Premium took 46.7 to 48.8 seconds, only a little longer than the download alone over one connection. **So the download probably limited the
reader.** The reader downloads and decodes at the same time, and how its time was split between the two was not measured. Azure's own count showed no storage request
refused for being too many.

**This does not predict a ratio.** With eight connections, decoding would matter, and this spike did not measure decoding alone.

## What this does not show

- Many partitions at once.
- Events of other sizes, or with compressed Capture blobs.
- A reader that makes several downloads at a time, or Spruit's own readers, in .NET or in Rust. Neither exists yet.
- Other sizes of hub, or other machines.
- Small differences. The Capture reader fetches nothing ahead during the warm-up, so its measured time includes the whole download of the first measured blob. The receiver may
  have fetched some measured events before its measured time began.

## Also seen: how a busy Capture blob is built

Four blobs, three from Premium and one from Standard, were looked at more closely. Each was about 105 MB and held about 79,000 events, uncompressed, in **52 to 88 Avro
blocks**. A block held 514 to 1,582 events and took 0.7 to 2.1 MB.
