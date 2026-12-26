# What a long read allocates

> *Measured on 24 December 2026, on files made for it. Rust allocates a few lists for each block and makes no allocation of its own for an event. .NET allocates 8 objects for a small event with two properties and 46 with twenty, after a change that removed what no program gets. In .NET, the memory in use after a full collection was within 12 kB of what it had been before the read, and half an hour of files of many sizes showed no clear upward trend in either language. Of five ways to fewer that were tried, three were timed a day later, in two changes. Both changes were too slow on some files, and neither is taken. One way is not worth taking further, and batches in memory that is used again stay an option.*

Programs read an event hub for weeks or months without a restart, so what each event costs in memory adds up to work for .NET's garbage collector. This page counts it. It gives counts and sizes. Times are only in [one section](#three-of-these-ways-timed), on three of the ways to fewer.

The counts and sizes are those of the library [at commit `f54373f`](https://github.com/pcshrosbree/spruit/commit/f54373fd676e1f7a5caaa87a71a380ed0909d0cf). "Before" is [commit `6c6c649`](https://github.com/pcshrosbree/spruit/commit/6c6c649), before [#231](https://github.com/pcshrosbree/spruit/pull/231). The programs that count are in [`spikes/allocations/`](../allocations/README.md). They call the decoder's own parts one after the other, as the first public read does, so that each step can be counted by itself. They let go of a block's events before they read the next block. Later measurements have programs of their own, and each says what differs.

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
- **Each file costs 2.5 kB to open,** once it is in memory. The first public read also makes the memory of its batch anew for each file, and this page counts it so where it doesn't say otherwise. That took 0.6 MB with small events and 2 properties, 1.4 MB with 20, and 0.2 MB with mixed blocks.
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

**With small events and mixed blocks, these full collections came mostly where the program held little memory of its own.** Here a program held many small objects beside the read. After 3 seconds that don't count, it read all blocks that were due in 40 seconds, at 20,000 events a second, or 500 with bodies of 200 KB. The table has the full collections of each run, with a new batch and a new list of events for each file, and with both kept. Each number is one run on .NET 11.0.1.

| The program holds | Small events, 20 properties: new | Kept | Mixed: new | Kept | Bodies of 200 KB: new | Kept |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Nothing else | 17 | 0 | 81 | 16 | 74 | 76 |
| 10 MB | 1 | 0 | 15 | 8 | 74 | 74 |
| 100 MB | 0 | 0 | 6 | 6 | 53 | 53 |
| 1 GB | 0 | 0 | 0 | 0 | 4 | 4 |

So keeping both from file to file saved full collections with small events and mixed blocks where the program held little else. At 100 MB and at 1 GB the counts were the same. With bodies of 200 KB it changed next to nothing at any size: the bodies themselves are large objects.

## Rust

An allocation here is a request for new memory or for another size of memory already held.

| | Allocations |
| --- | --- |
| Each event | None of its own. Lists grow by doubling, so a larger block needs a few more |
| Each block in the first public read, which gives it memory of its own | 30 to 107 on average, for blocks of 10 to 2,000 events |
| Each block, if the reader's parts are given the same batch again | 0 in uncompressed files, once its lists have grown, and 1 to 3 for each file beside those for opening it |
| Opening a file | 28, of 3.7 kB together, most of them to read its schema |

**A kept block can hold far more than its events need.** To read a file and keep all its blocks took, at the peak, 1.0 to 3.5 times the size of the uncompressed file, and the file's own bytes came on top. The highest was with small events and 20 properties. Each property has rows of its own, and lists that grow by doubling leave room unused.

## Half an hour of files of many sizes

The runs above read one file again and again. These picked one of 200 uncompressed files at random, again and again for 30 minutes: 88,000 to 147,000 reads of a file in each run. A file had 1 to 29 blocks, and a block 5 to 1,496 events with bodies from 8 bytes to 185 kB. The program kept some of what it read, and put new ones in the place of old ones at random: in .NET up to 20,000 events, and in Rust up to 100 blocks. So the two languages can't be compared by their sizes. One more run in each language let a little pile up on purpose, to show that a growth can be seen.

| | Events read | Memory in use, mean | Its trend, MB an hour | The same with a leak on purpose |
| --- | ---: | ---: | ---: | ---: |
| .NET, a new batch for each file | 353 million | 98 MB | +5 (−10 to +20) | |
| .NET, one batch for all | 377 million | 100 MB | +1 (−15 to +16) | +131 (+125 to +137) |
| Rust | 594 million | 140 MB | −16 (−35 to +3) | +96 (+75 to +117) |

- **There was no clear upward trend.** The mean and the trend are from the last 25 minutes, with a look every 30 seconds. The trend is a straight line through ten means of five looks each, with a rough range of 95 %. For .NET, "in use" is what the last full collection before a look had left. For Rust, it is what the program had asked for and not given back.
- **A growth inside these ranges can't be ruled out:** up to 20, 16 and 3 MB an hour. For the process's memory that was resident in RAM, the ranges are wider: up to +54, +82 and +19.
- **Free pieces in .NET's heap** took about 120 MB on average, more than what was in use. Their trend is not clear either: −13 MB an hour (−61 to +35) with a new batch for each file, and +24 (−35 to +84) with one for all.
- **A read of days or weeks** can still show what half an hour does not.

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

A small table holds the texts of keys seen lately. It has 256 places and takes only ASCII keys of up to 64 bytes, so it cannot grow. With 20 keys in each event that never come again, each event allocated as much as today. How such a table did in time, together with the next change, is [below](#three-of-these-ways-timed). The well-known keys of the system properties have had one text each since #231, so this counts only the keys that senders choose.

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

## Three of these ways, timed

On 25 December 2026 we timed two changes, which cover three of the ways, against the library [at commit `236904e`](https://github.com/pcshrosbree/spruit/commit/236904ed1a26da27fbc8c17829ae31ddc2e24c4d). **Both were too slow by the rule below, and neither is taken.**

- **.NET:** one text for a key that repeats, together with the offset as a number. After each 64 keys that it looked up, the table let the next 1,024 pass if it had known fewer than 25 of them.
- **Rust:** a new batch that starts from the block's record count. A list gave memory back only if more than half of it was unused.

Each file was read for 10 seconds in each of five rounds, from memory and uncompressed. In each round the library ran twice as it was, and each change twice. The table gives the difference in events a second, for each of the change's two series: the median of the five rounds, each time against the same one of the library's two runs in that round. "Noise" is the most that the library's own two runs differed in a round.

**The rule** was fixed before the runs. A change is too slow if, on any file, both its series are slower in every round, by a median of at least 3 % and of more than twice the noise.

| File | .NET | Noise | Rust | Noise |
| --- | --- | ---: | --- | ---: |
| Small events, 20 properties, the same keys in each | 15.7 and 14.1 % faster | 1.5 % | **5.7 and 5.3 % slower** | 0.6 % |
| Bodies of 200 KB | Not clear: 0.0 %, and 2.4 % faster | 3.9 % | 34 and 32 % faster | 4.0 % |
| Mixed | 9.6 and 11.8 % faster | 3.9 % | 14.5 and 15.9 % faster | 1.3 % |
| No key comes twice | Not clear: 6.1 % faster, and 0.4 % slower | 7.8 % | | |
| Half of the keys never come again | **6.0 and 6.6 % slower** | 1.2 % | | |
| 100 events with known keys, then 100 with new ones | 6.7 and 7.3 % faster | 1.4 % | | |
| A block with 20 properties an event, then one with 2 | | | **7.8 and 7.1 % slower** | 0.5 % |

With its last eight blocks kept, the Rust change needed 15 to 29 % less memory on three of the four files, and 10 % more on the one whose blocks alternate. This compares the medians of five runs. For each run, it is the process's peak less what it had once the file was loaded, so it includes the block being read and what the allocator holds back.

A second, shorter measurement looked for the causes. The forms took turns: each read for a twentieth of a second that did not count and then for a tenth that did. These numbers are the time that a block takes.

- **The .NET change was shown to gain only where 90 % of the keys come again.** Here its table was always on, in files with nine shares of keys that come again. Against the library as it was, a block took 15 % longer with none, 12 % with half, 6 % with 70 % and 1 % with 80 %, and 4 % less time with 90 %. With all of them, the library's own two runs differed too much to say.
- **The cause of the Rust loss is not known.** It did not come back: with eight blocks kept, a block took 10.7 % less time than with the library as it was on small events, and 7.5 % less on alternating blocks. But with no block kept, the change took 5.3 % longer on alternating blocks than its own build with the change switched off.
- **A part of the difference may come from the build.** With the change switched off, the Rust build that contained it still took 7 to 8 % less time than the plain build on those two files, and 2.3 % less on mixed blocks. That build has a little more code even then, so this doesn't show what the compiler alone does. These runs had one build of each form, which is too few to judge a difference of a few per cent.
- **A busy computer gave no sign of these losses.** Processor time was counted there, not events a second. Against the library as it was, the .NET change took 9 % less where half of the keys never come again. The Rust change took 4 % less on small events and the same on alternating blocks.

## What the counts say about a read of months

- **We saw nothing pile up** in half an hour and several hundred million events, in .NET or in Rust, within the ranges above. That is not a read of months.
- **A program that reads slowly has few collections.** At 1,000 small events a second, .NET allocates 0.7 to 3.5 MB a second. By the numbers above, that is a collection every 4 to 22 seconds, which keeps 1 to 4 MB.
- **We expect them to matter most,** though this was not measured, for a busy reader, for one with bodies above 85,000 bytes, where nearly every collection was a full one, and for a program that keeps many events or blocks.

## What this does not show

- **Most of what concerns time:** how long a collection stops a program, how fast the other two ways are, and what each of the two .NET changes that were timed together does by itself.
- **Fragmentation over days or weeks.** Half an hour is the longest run here.
- **Real files, the live source and the merge.** The sizes and properties are invented.
- **Memory outside .NET's heap,** such as that of the runtime's decompressor. In Rust, what the system gives a program can be more than the program asked for.
- Windows and macOS.

## What was run

- **Files,** but for the half hour: 24 blocks each, of 0.7 to 2.1 MB uncompressed in the files with equal blocks. Bodies of "64 KB" and "200 KB" have 65,536 and 204,800 bytes. The mixed file has 3,114 events of any size, with 2 or 20 properties.
- **.NET:** `GC.GetAllocatedBytesForCurrentThread` around each step, after a warm-up. The default workstation collector.
- **Rust 1.100.1:** an allocator that counts each call and passes it to the system's.
- **A check that the counts can fail:** one more allocation for each event, put in on purpose, showed up exactly in both languages, in the step where it was made. Each .NET prototype was also broken on purpose, and its comparison of events noticed.
- **The counting programs in the repository ran twice,** the second time by following the README from the start. The trials that count what the five ways allocate are single runs. The bytes for each event agreed within 0.04 %, and all of Rust's numbers were the same.
- **The runs of 40 seconds and of 30 minutes** were made once each, on .NET 11.0.1 and Rust 1.100.1, while the computer was busy with other work. The reader is that of commit `f54373f`. Each of the long runs had a memory limit of 2,300 MiB. Their programs are not in the repository, so these two parts cannot be reproduced from it alone.
- **The machine:** Linux, AMD Ryzen 9 9950X. The times come from a second, quiet computer with the same processor and one thread for each core, but for the ones from a busy computer, which was the first. The programs that timed are not in the repository, so that section cannot be reproduced from it alone.
