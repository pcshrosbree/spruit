# Memory, credit and takeover run: checks 2 and 3 of decision 0018

> *On 24 and 25 December 2026 (UTC) we ran both .NET AMQP libraries against one Standard namespace, from a machine in the same Azure region. **Microsoft.Azure.Amqp and AMQP Lite both clear checks 2 and 3 of [decision 0018](../../docs/decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md).** Over 2 million events of 1 KB and 1 million of 64 KB, managed and native memory didn't grow by more than the limits set beforehand. No event came beyond the credit given. Every takeover ended the first link with `amqp:link:stolen`, and no network failure did.
> **Two findings for a live reader:** with `Dispose` alone, `Microsoft.Azure.Amqp` received 5,000 of 6,000 events. For the next minute it received nothing, and neither the link nor the connection gave notice of an ending. In a separate run with `DisposeDelivery` for each message, it received all 6,000. And AMQP Lite gave no notice within five minutes that its connection had gone silent.*

For each library we ran two memory checks, one credit check and one takeover check. The rules were written before the run. None of the eight results called for a repeat. The program that made the readings is, in a later version, in [`spikes/amqp/memory/`](../amqp/memory/README.md), with [the rules and the judge](../amqp/judge/RULES.md) beside it. The [load generator](../load-generator/README.md) filled the hubs. The raw logs are not published.

| Check | Microsoft.Azure.Amqp 2.7.5 | AMQPNetLite.Core 2.5.5 |
| --- | --- | --- |
| 2. Memory, bodies of 1 KB | No growth above the limits | No growth above the limits |
| 2. Memory, bodies of 64 KB | No growth above the limits | No growth above the limits |
| 3. Credit | Clear | Clear |
| 3. Takeover | Can be told apart from a network failure | Can be told apart from a network failure |

## Memory

Each run was one process with one connection. It received 2 million events with bodies of 1,024 bytes over one link, or 1 million with 65,536 bytes over 32 links, one for each partition. (The decision asks for 1 million of each.) Before the first event and after every 50,000, when all events had been given back to the library, it forced two full garbage collections and read two values:

- **Managed memory:** `HeapSizeBytes` less `FragmentedBytes`, after the second collection.
- **Native memory:** what the C library's allocator counts as in use, `uordblks` + `hblkhd` of glibc's `mallinfo2()`.

The first 30 % of a run is its warm-up. **Growth** is the lower of the last two readings, less the lower of the two from the end of the warm-up on, divided by a fixed number of events: those from the end of the warm-up to the second-last reading. At 1 KB these are readings 39 and 40 against 12 and 13, and 1,350,000 events; at 64 KB, 19 and 20 against 6 and 7, and 650,000. A run passes if neither growth is above its limit.

Growth in bytes for each event:

| Body | Library | Managed | Limit | Native | Limit |
| --- | --- | --- | --- | --- | --- |
| 1 KB | Microsoft.Azure.Amqp | 0.017 | 0.5 | -0.066 | 0.5 |
| 1 KB | AMQP Lite | -0.006 | 0.5 | 0.013 | 0.5 |
| 64 KB | Microsoft.Azure.Amqp | -0.31 | 5 | -0.13 | 1 |
| 64 KB | AMQP Lite | -0.06 | 5 | -0.11 | 1 |

All 124 readings are in [a file beside this page](memory-credit-takeover-readings.csv). From the end of the warm-up on, in millions of bytes for the whole process, our test program included:

| Body | Library | Managed | Native | Resident, first and last |
| --- | --- | --- | --- | --- |
| 1 KB | Microsoft.Azure.Amqp | 0.56 to 0.60 | 4.1 to 6.1 | 96.8, 100.1 |
| 1 KB | AMQP Lite | 0.57 to 0.61 | 4.0 to 6.0 | 96.7, 103.0 |
| 64 KB | Microsoft.Azure.Amqp | 5.5 to 5.8 | 3.9 to 4.1 | 101.5, 103.0 |
| 64 KB | AMQP Lite | 4.69 to 4.73 | 4.0 to 4.1 | 84.1, 85.6 |

**The process's resident memory did rise in all four runs,** in steps, by 1.5 to 6.3 million bytes. It plays no part in the verdict. The file also gives the bytes that glibc's allocator holds free, and those that the garbage collector has committed. These readings don't show what made it rise, or whether it would go on.

### What each event allocates

Managed bytes allocated for each event after the warm-up, by the whole process. This counts what was allocated, not what stayed in use.

| Body | Message, without the transfer frames | Microsoft.Azure.Amqp | AMQP Lite |
| --- | --- | --- | --- |
| 1,024 | 1,372 | 928 | **5,434** |
| 65,536 | 65,884 | 5,246 | **201,949** |

With AMQP Lite, the process allocated about five times the body at 1 KB, and three times at 64 KB. Decision 0018 doesn't call that a blocker, but asks for it to be raised with the library's authors.

**Our program ran without AMQP Lite's own buffer pool,** which its documentation [describes as a way to reduce allocation](https://github.com/Azure/amqpnetlite/blob/master/docs/articles/buffer_management.md). A program switches it on with `ConnectionFactory.BufferManager`. On 25 December we made a separate test without a hub: a listener and a receiver, both on AMQP Lite 2.5.5, in processes of their own on one computer, without TLS. The receiver looked only at each body's length in the library's buffer, and didn't copy the body. After 20,000 messages of warm-up, the receiving process allocated in managed memory, in bytes for each message:

| Body | Without the pool | With the pool |
| --- | --- | --- |
| 1,024 | 2,750 | 1,630 |
| 65,536, in two frames | 198,800 | **2,100** |
| 65,536, in one frame | 67,300 | Not measured |

AMQP Lite adds the later frames of a message to the buffer of the first. If there is no room, it allocates a buffer of at least twice the size and copies the first frame into it. That accounts for the extra allocation with two frames in this test, and could explain the hub's result at 64 KB. We don't know why the hub run allocated more at 1 KB. We haven't tried the pool against a hub, or looked for growth of the memory with it. A program that uses the pool has to call `Dispose` on every message, or the buffer doesn't go back.

### What the limits let pass

At 1,000 events a second, 0.5 bytes for each event are 43 MB a day. Native memory also goes up and down by itself, which can hide a leak somewhat larger than the limit. We planted native leaks of known sizes in trials against a fake AMQP peer. All that were missed were with `Microsoft.Azure.Amqp`:

- **At 64 KB,** 4 of 9 leaks of 1.7 bytes for each event were missed. All of 2, 2.5 and 3 bytes were caught. From the largest swing that we saw, we estimate that a leak of about 2.5 bytes can pass, or 216 MB a day at 1,000 events a second.
- **At 1 KB,** 1 of 3 leaks of 0.65 bytes was missed. We estimate that a leak of about 2.6 bytes can pass, or 225 MB a day.

These are estimates and not upper bounds.

## Credit

With automatic credit off, each link opened without credit and was then given credit for 1, 10, 100, 1, 10, 100 and 1 events, each time after the credit before was used up. The receiver waited 10 seconds after the opening, and again after the events of each grant.

**Each grant brought exactly its number of events, and none came in any of the eight waits.** That is 223 events for each library. The partition held 1,500, and another reader found the next one still there afterwards.

## Takeover

Each library went through three rounds of four cases: a second receiver with a higher epoch, a TCP reset, an orderly TCP close, and five minutes in which nothing passed in either direction. Every receiver had a connection of its own. A relay on the same machine made the three network failures. The table shows the condition with which **the first receiver's link** ended. All three rounds agree.

| What happened | Microsoft.Azure.Amqp | AMQP Lite |
| --- | --- | --- |
| Another receiver took over | **`amqp:link:stolen`** | **`amqp:link:stolen`** |
| Reset | No condition | `amqp:connection:forced` |
| Orderly close | No condition | `amqp:connection:forced` |
| Silence | `amqp:connection:forced`, after 120 seconds | **No notice of an ending within five minutes** |

- **`amqp:link:stolen` is the sign that the rules had named beforehand.** It came in all six takeovers and in none of the 18 network failures.
- **The other conditions differ between the libraries,** and so do the errors on the connection: with an orderly close, `Microsoft.Azure.Amqp` gave `amqp:connection:forced` there and none on the link.
- **The notice of a takeover came 4.9 to 5.0 seconds after the second receiver's link had opened.** We didn't measure whether the first one still got events in that time.
- **After a takeover, the first receiver's connection gave no notice of an ending** in the minute that we watched.

## More than 5,000 events on one link

`Microsoft.Azure.Amqp` was asked for 6,000 events on one link, twice:

| Called for each message | Received |
| --- | --- |
| `DisposeDelivery` and `Dispose` | 6,000 |
| `Dispose` alone | **5,000. Then nothing for a minute, with no notice of an ending from the link or the connection** |

This fits the session's window of 5,000 transfers, which ran out in the same way [against a fake peer](spike-d.md#check-1-native-aot-blocker-1). A reader on this library should therefore call `DisposeDelivery` for every message.

## What was run

- **The hubs:** one Standard namespace with 40 throughput units, without Capture. One hub held 2 million events of 1,024 bytes on one partition, one 1 million of 65,536 bytes on 32 partitions, and one 1,500 events of 1,024 bytes on each of 4 partitions, for credit and takeover.
- **The machine:** a Standard_D4as_v6 virtual machine with Ubuntu 24.04, glibc 2.39 and .NET 10.0.16, with the workstation garbage collector, not concurrent. The connections used TLS.
- **Sign-in:** one managed identity filled the hubs. Another, with the role Azure Event Hubs Data Receiver on the namespace, made every run. The hub refused it a sending link, both before and after it had read events.
- **Events a second,** with the pauses for the readings: 16,800 with `Microsoft.Azure.Amqp` and 15,200 with AMQP Lite at 1 KB; 860 and 890 at 64 KB. This is no comparison of the libraries' speed.
- **Beside it:** another run used a namespace of its own from 00:23 UTC, and other programs were built from 01:26 to 01:37 on the workstation that started our runs. Ours ran on the machine in Azure, from 23:57 to 01:35, and we saw no effect in their logs.
- **The Kafka endpoint was on,** although our template asked for it to be off. Microsoft says that it [is enabled automatically](https://learn.microsoft.com/azure/event-hubs/event-hubs-quickstart-kafka-enabled-event-hubs#create-an-azure-event-hubs-namespace) when a namespace is created.

## What this does not show

- **Memory over many hours,** with links that open and close often, with errors, or with a consumer slower than the hub. The longest memory run took 19 minutes.
- **Growth that is over before the warm-up ends,** or that only the last reading shows.
- **A small leak on one of the 32 links,** since all are measured together.
- **Whether receive buffers go back to the library's pool,** which decision 0018 names as a doubt.
- **Credit withheld for longer than 10 seconds,** credit added before the earlier credit is used up, or events that a library received and kept to itself.
- **Other tiers, regions and operating systems.**
