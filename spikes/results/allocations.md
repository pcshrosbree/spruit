# What a long read allocates

> *Measured on 24 December 2026, on files made for it. Rust allocates a few lists for each block and makes no allocation of its own for an event. .NET allocates 8 objects for a small event with two properties and 46 with twenty, after a change that removed what no program gets. In .NET, the memory in use after a full collection was within 12 kB of what it had been before the read. Of five ways to fewer that were tried, four are worth taking further, and one is not.*

Programs read an event hub for weeks or months without a restart, so what each event costs in memory adds up to work for .NET's garbage collector. This page counts it. It gives counts and sizes, not times.

The numbers are those of the library [at commit `f54373f`](https://github.com/pcshrosbree/spruit/commit/f54373fd676e1f7a5caaa87a71a380ed0909d0cf). "Before" is [commit `6c6c649`](https://github.com/pcshrosbree/spruit/commit/6c6c649), before [#231](https://github.com/pcshrosbree/spruit/pull/231). The programs that count are in [`spikes/allocations/`](../allocations/README.md). They call the decoder's own parts one after the other, as the first public read does, so that each step can be counted by itself. They let go of a block's events before they read the next block.

## .NET, for each event

An event here has memory of its own, so a program can keep it ([decision 0036](../../docs/decisions/0036-who-owns-an-events-memory.md)). Both events have a body of 200 bytes, and come from uncompressed files. The properties are those that the sender sets. .NET 10.0.16 and 11.0.1 gave the same numbers.

| What is allocated | 2 properties: objects | Bytes | 20 properties: objects | Bytes |
| --- | ---: | ---: | ---: | ---: |
| The event | 1 | 128 | 1 | 128 |
| Its body | 1 | 224 | 1 | 224 |
| Its properties: the array | 1 | 88 | 1 | 664 |
| Their keys, the same texts in every event | 2 | 72 | 20 | 1,096 |
| Their texts and byte strings | 1 | 40 | 14 | 736 |
| Message fields, and an annotation | | | 2 | 224 |
| The key of a system property that is not a well-known one | | | 1 | 64 |
| Texts of the system properties | 1 | 48 | 5 | 272 |
| The offset's text, which a program cannot ask for yet | 1 | 48 | 1 | 48 |
| **Together** | **8** | **648** | **46** | **3,456** |
| Before | 13 | 1,016 | 54 | 4,104 |

- **The list is complete for these events,** once a batch has grown and is used again. It was worked out from the events and each object's size. The bytes that the runtime counted while decoding were the same, to the byte. Working out the events' values took 0.2 to 2.2 kB more for each file.
- **With large bodies, the body is nearly everything:** 95 to 99 % of the bytes at 64 KB in uncompressed files.
- **Each file costs 2.5 kB to open,** once it is in memory. The first public read also makes the memory of its batch anew for each file, and the rest of this page counts it so. That took 0.6 MB with small events and 2 properties, 1.4 MB with 20, and 0.2 MB with mixed blocks.
- **So a file of one block gained little from the change:** it allocates 8 % less with 2 properties, and 1 % more with 20. A hub with little traffic writes such files.

### What the garbage collector does with it

The same uncompressed file again and again, with a new batch for each time, as in the public read. A range covers .NET 10 and 11, two runs of each.

| File | Collections for each GB allocated | Of these, full ones | Full ones before | Kept by a collection, mean of those looked at |
| --- | ---: | ---: | ---: | ---: |
| Small events, 2 properties | 69 to 71 | 10 to 12 | 0 | 1.0 MB |
| Small events, 20 properties | 65 | 6 | 0 | 3.7 MB |
| Bodies of 64 KB | 59 to 60 | 0 to 1 | 0 | 1.1 to 1.2 MB |
| Bodies of 200 KB | 10 to 22 | all | nearly all | 1.5 to 2.2 MB |
| Mixed: 24 blocks with bodies from 16 bytes to 93 kB | 64 | 7 | 0 | 1.4 to 1.6 MB |

- **The full collections with small events and mixed blocks came with #231.** Its batch uses its memory again from block to block, but each file makes a new batch. When the batch and the list of events were kept from file to file, there was no full collection in 40 passes over each of three files, on .NET 10. With new ones for each file there were 12 to 40. The likely reason is that the batch's arrays are large objects for blocks with many events. What these collections cost in time is not known: the programs ran on a busy computer. A reader of many files can keep its batch.
- **What a collection keeps** is what it looked at and found in use, which is not always all that is in use. It goes with the size of a block: the events of the block that is being read are all in use at once. The programs look after each block, and see only the last collection since the look before. By the counts they saw about nine in ten of them or more. The memory of the file itself is left out.
- **An object of 85,000 bytes or more, its header included, is a large object,** which .NET collects only in a full collection.
- **Nothing piled up.** After up to 1.9 million events, the memory in use after a full collection was within 12 kB of what it had been before them.

How often a collection comes depends on the computer too, so another one can give other numbers.

## Rust

An allocation here is a request for new memory or for another size of memory already held.

| | Allocations |
| --- | --- |
| Each event | None of its own. Lists grow by doubling, so a larger block needs a few more |
| Each block in the first public read, which gives it memory of its own | 30 to 107 on average, for blocks of 10 to 2,000 events |
| Each block, if the reader's parts are given the same batch again | 0 in uncompressed files, once its lists have grown, and 1 to 3 for each file beside those for opening it |
| Opening a file | 28, of 3.7 kB together, most of them to read its schema |

**A kept block can hold far more than its events need.** To read a file and keep all its blocks took, at the peak, 1.0 to 3.5 times the size of the uncompressed file, and the file's own bytes came on top. The highest was with small events and 20 properties. Each property has rows of its own, and lists that grow by doubling leave room unused.

## Compressed files, in both languages

A file compressed with `deflate` needs a buffer for its largest block. Each file gets a new one, which grows by doubling. For the largest block here, that asked for 8.3 MB in all, to end with a buffer of 4.2 MB. In Rust, decompressing takes 6 to 8 allocations for each file, one of them for the decompressor itself. In .NET, reading such files had full collections: 6 to 16 for each GB with small events and 7 to 9 with bodies of 64 KB, the batch's own included. We have not seen a real file with `deflate` yet ([CAP-15](../../spec/capture-file.md)). A reader of many files can keep this buffer too.

## Ways to fewer

Each was tried in a throwaway change of the library's first public read. Those changes are not in the repository, so this section cannot be reproduced from it alone. Without a change, that read allocates 662 bytes for a small event with 2 properties and 3,486 with 20, the batch's own memory included. The first three trials below have a number of their own to compare with, 670 and 3,494: one of them needs a new field of 8 bytes in the event, and it was there in every run. The numbers of this paragraph are rounded.

Each program compared the events of every way with those of today, by a checksum over most of their values, for the files it read. The checksums agreed. They leave out the merge time and the names of lost keys. In .NET's first three trials they also leave out the content type and the correlation id, and in Rust the offset.

### .NET: one text for a key that repeats

| | 2 properties | 20 properties |
| --- | ---: | ---: |
| Saved for each event, beyond #231 | 72 bytes, 11 % | 1,096 bytes, 31 % |
| All 48,000 events kept, before and after | 32.0 and 28.5 MB | 166.7 and 114.1 MB |

A small table holds the texts of keys seen lately. It has 256 places and takes only ASCII keys of up to 64 bytes, so it cannot grow. With 20 keys in each event that never come again, each event allocated as much as today. What the look-up costs in time is not known. The well-known keys of the system properties have had one text each since #231, so this counts only the keys that senders choose.

### .NET: the offset as a number

The text of the offset takes 48 bytes. An offset of up to 18 digits without a zero in front fits into 8, and gives the same text again. Any other form stays a text. The trial saved 48 to 50 for each event. In the library, the number would take 8 of them in the event, so by our estimate about 40 would remain. A checkpoint can name any event and stores its offset, so it cannot simply be dropped.

### .NET: bodies in shared arrays, which we would not do

Several bodies can share one array and still be safe to keep. In the trial, a body of more than 16 KB kept an array of its own beside the arrays of 64 KB, and one array for each block was as long as all of the block's data. With arrays of 64 KB that saved 23 bytes for each small event, about the header of an array. With mixed blocks it took 117 bytes more for each event. But the garbage collector keeps an array as long as one body in it is in use:

| One event in a hundred kept | Each body has its array | Arrays of 64 KB | One array for each block |
| --- | ---: | ---: | ---: |
| Small events, 2 properties | 0.3 MB | 9.8 MB | 16.0 MB |
| Small events, 20 properties | 1.7 MB | 11.2 MB | 50.4 MB |
| Mixed | 0.5 MB | 1.9 MB | 31.2 MB |

One array for each block was also a large object in these files, and brought more full collections.

### .NET: batches in memory that is used again

This is the option that decision 0036 describes. The prototype leaves out two rules of the [event model](../../spec/event-model.md): repeated keys and lost values.

- **Once its pool had batches, it allocated nothing for an event,** and about 2.4 kB for each file. In ten reads of a file there was no collection, against 22 to 109 with small events in the default form.
- **The arrays of one batch had room for 1.0 to 4.2 MB.** A slow program that held 8 batches left a pool with room for 9 to 38 MB, and needed no new batch once it had them.
- **A program that never gave a batch back** allocated from 9 % less than in the default form to about the same. With small events and 20 properties it had 27 full collections, against 10.
- **Text is the limit.** Making .NET strings of the partition key and of the properties' keys and texts brought back 160 to 1,800 bytes for each event. Without that, a program has to read text as UTF-8 bytes.

What happened when the program broke the rules:

| Mistake | What it saw |
| --- | --- |
| It read an event after its batch was given back | An exception |
| It read a body that it had kept from such a batch | **Sometimes another event's bytes, with no error** |
| It gave a batch back twice, the second time after somebody else had it | Two owners of one batch |

### Rust: how large a new batch starts

| Every block kept | Small events, 20 properties: allocations | Held | Mixed: allocations | Held |
| --- | ---: | ---: | ---: | ---: |
| Today: starts empty and grows | 2,570 | 169.5 MB | 1,633 | 60.2 MB |
| Starts as large as the last block | 259 | 118.2 MB | 470 | 53.7 MB |
| Starts from the block's record count | 250 | 118.2 MB | 291 | 50.0 MB |
| The same, and gives back what it does not use | 278 | 113.8 MB | 411 | 37.3 MB |

The first way takes the lengths of the last block's lists. The other two take the record count for the list of events, and scale the lengths of the last block's other lists by how many records this block has for each event of the last one, up to the block's size. Once the block is decoded, all three also make room for the events' final rows, from the numbers that are then known. The count of records is a claim in the file, so it needs a bound. A damaged block of 6 MB that claimed a million records got 449 MB in advance when only the batch's limit of 512 MB applied. With a bound of four times the block's uncompressed data it got nothing in advance, and the read took 8 kB at its peak. A block of real events with very many short properties can go over that bound too. Its lists then start empty.

## What the counts say about a read of months

- **Nothing piled up in .NET** over 1.9 million events, and a Rust batch that was used again stopped growing. One file again and again is not a read of months.
- **A program that reads slowly has few collections.** At 1,000 small events a second, .NET allocates 0.7 to 3.5 MB a second. By the numbers above, that is a collection every 4 to 22 seconds, which keeps 1 to 4 MB.
- **We expect them to matter most,** though this was not measured, for a busy reader, for one with bodies above 85,000 bytes, where nearly every collection was a full one, and for a program that keeps many events or blocks.

## What this does not show

- **Time:** how long a collection stops a program, and what each way costs or gains in speed.
- **Fragmentation** over a long time. One file was read again and again. A real read has blocks of ever other sizes.
- **Real files, the live source and the merge.** The sizes and properties are invented.
- **Memory outside .NET's heap,** such as that of the runtime's decompressor. In Rust, what the system gives a program can be more than the program asked for.
- Windows and macOS.

## What was run

- **Files:** 24 blocks each, of 0.7 to 2.1 MB uncompressed in the files with equal blocks. Bodies of "64 KB" and "200 KB" have 65,536 and 204,800 bytes. The mixed file has 3,114 events of any size, with 2 or 20 properties.
- **.NET:** `GC.GetAllocatedBytesForCurrentThread` around each step, after a warm-up. The default workstation collector.
- **Rust 1.100.1:** an allocator that counts each call and passes it to the system's.
- **A check that the counts can fail:** one more allocation for each event, put in on purpose, showed up exactly in both languages, in the step where it was made. Each .NET prototype was also broken on purpose, and its comparison of events noticed.
- **The counting programs ran twice,** the second time by following the README from the start. The trials of the five ways are single runs. The bytes for each event agreed within 0.04 %, and all of Rust's numbers were the same.
- **The machine:** Linux, AMD Ryzen 9 9950X.
