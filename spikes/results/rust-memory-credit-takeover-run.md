# Memory, credit and takeover run for Rust: `fe2o3-amqp`

> *On 25 December 2026 (UTC) we made the checks of the [run for .NET](memory-credit-takeover-run.md) with the Rust AMQP library `fe2o3-amqp` 0.18.4, against one Standard namespace, from a machine in the same Azure region. **Over 2 million events of 1 KB and 1 million of 64 KB, memory didn't grow by more than the limits set beforehand. No event came beyond the credit given. Every takeover ended the first link with `amqp:link:stolen`, and no network failure did.** The library noticed a silent connection after 60 seconds, the idle time that our program had set.
> These results decide nothing by themselves. They are evidence for the choice of the Rust transport ([decision 0010](../../docs/decisions/0010-amqp-transport.md)).*

The rules were written before the run. They are those of the run for .NET, with closer limits for memory, and with other ways to receive a message and to count memory. None of the four results called for a repeat. The programs that made this run are not in the repository yet, and its raw logs are not published.

| Check | `fe2o3-amqp` 0.18.4 |
| --- | --- |
| Memory, bodies of 1 KB | No growth above the limits |
| Memory, bodies of 64 KB | No growth above the limits |
| Credit | Clear |
| Takeover | Can be told apart from a network failure |

The library's `recv` call gave our program each message decoded. The program accepted it and dropped it.

## Memory

Each run was one process with one connection. It received 2 million events with bodies of 1,024 bytes over one link, or 1 million with 65,536 bytes over 32 links, one for each partition. Before the first event and after every 50,000, when all events had been dropped, it waited 50 milliseconds, so that the library's own tasks could end, and read two values:

- **Rust's memory:** the bytes that Rust code has allocated and not released. The program's own allocator counts them.
- **All memory from the C library's allocator:** `uordblks` + `hblkhd` of glibc's `mallinfo2()`. It holds Rust's memory and that of C code, such as the TLS library's.

**Growth** is computed [as for .NET](memory-credit-takeover-run.md#memory): the lower of the last two readings, less the lower of the two from the end of the warm-up on, divided by a fixed number of events. The first 30 % of a run is its warm-up. At 1 KB these are readings 39 and 40 against 12 and 13, and 1,350,000 events; at 64 KB, 19 and 20 against 6 and 7, and 650,000. A run passes if neither growth is above its limit. The limits are closer than for .NET, because Rust has no garbage collector and its memory can be counted to the byte.

Growth in bytes for each event:

| Body | Rust's memory | Limit | glibc's count | Limit |
| --- | --- | --- | --- | --- |
| 1 KB | -0.013 | 0.1 | -0.003 | 0.1 |
| 64 KB | 0.000 | 0.25 | 0.017 | 0.25 |

All 62 readings are in [a file beside this page](rust-memory-credit-takeover-readings.csv). From the end of the warm-up on, in millions of bytes for the whole process, our test program included:

| Body | Rust's memory | glibc's count | Resident, first and last |
| --- | --- | --- | --- |
| 1 KB | 0.30 to 0.33 | 0.60 to 0.62 | 12.6, 12.7 |
| 64 KB | 1.146, the same at every reading | 1.52 to 1.53 | 14.8, 14.8 |

**Resident memory plays no part in the verdict.** Here it hardly changed. In trials without a planted leak against a fake AMQP peer on our own computer, it rose by up to 188 million bytes at 64 KB between the end of the warm-up and the last reading, while the growth of both counts stayed well below the limits. We think that glibc's allocator kept that memory for later, but the trials don't prove it. The file also gives the bytes that the allocator holds free.

### What each event allocates

Bytes that Rust code allocated for each event after the warm-up, in the whole process. This counts what was allocated, not what stayed in use.

| Body | Read above TLS, AMQP frames included | Allocated |
| --- | --- | --- |
| 1,024 | 1,402 | **8,680** |
| 65,536 | 65,941 | **268,758** |

So the process allocated about eight times the body at 1 KB, and four times at 64 KB. In the trials against the fake peer it was less: about 3,950 and 203,000 bytes. We don't know why. Our count of the bytes read includes AMQP frames; the message sizes on the page for .NET leave out the transfer frames. So those two figures can't be compared directly.

### What the limits let pass

At 1,000 events a second, 0.1 bytes for each event are 9 MB a day, and 0.25 are 22 MB. In trials against the fake peer we planted 24 small leaks, in Rust's memory and in that of C code: 0.2 bytes for each event at 1 KB, and 0.4 at 64 KB. **All 24 were found.** A smaller leak may pass.

## Credit

With automatic credit off, the link opened without credit and was then given credit for 1, 10, 100, 1, 10, 100 and 1 events, each time after the credit before was used up. The receiver waited 10 seconds after the opening, and again after the events of each grant.

**Each grant brought exactly its number of events, and none came in any of the eight waits.** That is 223 events, in the order that another reader, on a .NET library, had listed before. The partition held 1,500, and that reader found the next one still there afterwards. The library also has an error for a message beyond the credit, which it doesn't hand over; that error never came.

## Takeover

There were three rounds of four cases: a second receiver on the same partition and in the same consumer group, with the next higher epoch; a TCP reset; an orderly TCP close; and ten minutes in which nothing passed in either direction. As for .NET, only notices in the first five of those ten minutes counted. Every receiver had a connection of its own. A relay on the same machine made the three network failures. The table shows how **the first receiver's link** ended. All three rounds agree.

| What happened | The link's condition | When |
| --- | --- | --- |
| Another receiver took over | **`amqp:link:stolen`** | 4.9 to 5.0 seconds after the second receiver's link had opened |
| Reset | None. The error says that the connection stopped | At once |
| Orderly close | None. The same error | At once |
| Silence | None. The same error | After 60 seconds |

- **`amqp:link:stolen` is the sign that the rules had named beforehand.** It came in all three takeovers and in none of the nine network failures.
- **The three network failures give the same errors:** `TransportError` on the connection, and `SessionStopped`, with the reason that the connection had stopped, on the link. They differ only in when they come.
- **We didn't measure whether the first receiver still got events** in the five seconds before its link ended.
- **The 60 seconds of the silent case are the idle time that our program had set** for the connection.
- **After a takeover, the first receiver's connection gave no notice of an ending** in the minute that we watched.

## More than 5,000 events on one link

The library was asked for 6,000 events on one link, and received all of them. [In the run for .NET](memory-credit-takeover-run.md#more-than-5000-events-on-one-link), `Microsoft.Azure.Amqp` 2.7.5 stopped after 5,000 with `Dispose` alone, and received all 6,000 with `DisposeDelivery` as well.

## What was run

- **The hubs:** one Standard namespace with 40 throughput units, without Capture. The first held 2 million events of 1,024 bytes on one partition. The second held 1 million of 65,536 bytes on 32 partitions. The third, for credit and takeover, held 1,500 of 1,024 bytes on each of 4 partitions.
- **The machine:** a Standard_D4as_v6 virtual machine with glibc 2.39. The program was built with Rust 1.100.1, and its connections used TLS by `rustls` 0.23.49.
- **Sign-in:** one managed identity filled the hubs. Another, with the role Azure Event Hubs Data Receiver on the namespace, made every run. The hub refused it a sending link, both before and after it had read events.
- **Events a second,** with the pauses for the readings: 9,800 at 1 KB and 910 at 64 KB. This is no measure of the library's speed.
- **The Kafka endpoint was on,** as Azure sets it.

One reading from this run is not reported here.

## What this does not show

- **Memory over many hours,** with links that open and close often, with errors, or with a consumer slower than the hub. The longest of these memory runs took 18 minutes, and no token was renewed in any of them. Renewal was [measured in another run](renewal-run.md#token-renewal).
- **Memory outside both counts:** the stacks of threads, and memory that is mapped without the C library's allocator.
- **Growth that is over before the warm-up ends,** or that only the last reading shows.
- **A small leak on one of the 32 links,** since all are measured together.
- **Credit withheld for longer than 10 seconds,** credit added before the earlier credit is used up, or events that a library received and kept to itself.
- **Other tiers, regions, operating systems and versions of the library.**
