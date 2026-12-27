# A hub deleted and made again, a receiver that falls silent, and what Capture stores

> *One Standard namespace, 27 December 2026 (UTC), about 10 minutes of measurements. **A hub was deleted and made again under the same name. Its sequence numbers began at 0 again, and an old and a new event with the same number had the same offset too;** all bodies had one length. With 10 events on each partition, it refused starts at the old numbers and offsets that we tried. With 50 on each, the same starts gave other events, without an error. Capture put the files of both hubs into the same folders. **A receiver that fell silent still took up one of the five places that a consumer group has on a partition, for about four minutes** after its last byte to the hub; no receiver had an owner level. When the connection to the hub was closed instead, the next receiver got in at the first try. Capture stored properties of ten AMQP types as a `long` or a string, as in our first spike, and a sequence and a value as the body in their encoded form, and a hub set to `AvroDeflate` wrote uncompressed files again.*

We wrote down what we expected before the run. The programs used for it are not in the repository, and its raw records are not published, but for [14 events](../../testdata/pairs/README.md) from the parts on property types and on bodies, each as the message and as Capture's file. A second, separately written program checked the numbers of files and events, the stored values and bodies, the offsets, the time between the old and the new events, and the times of the silent receivers.

## A hub that is deleted and made again

The hub had two partitions and Capture. Each partition got 40 events with bodies of 48 bytes. When all 80 were in Capture's files, we deleted the hub, and made it again with the same name, the same settings and the same place for its files. The new hub first got 10 events on each partition, and later 40 more on each.

- **How long it took:** the hub was gone from Azure's list 8 seconds after we asked for its deletion. We then listed Capture's files once more. The first request to make the hub again succeeded, and the new hub was there 40 seconds after the old one had gone from the list.
- **The sequence numbers began at 0 again,** on both partitions.
- **The offsets were the same again.** On each partition, all 40 pairs of an old and a new event with the same number had the same offset too. All bodies had the same length; we didn't try others.
- **The enqueued times differed.** On each partition, the first new event came about 83 seconds after the last old one.

### Starts at a saved place

On each partition we had noted the number, the offset and the enqueued time of two old events, those with the numbers 20 and 39. On the new hub we then opened a receiver for each start, with a filter for that number, offset or time:

| Start | With 10 events on the partition | With 50 |
| --- | --- | --- |
| At the old number | Refused, 4 of 4 | The new event 20 or 39, 4 of 4 |
| After the old number | Refused, 4 of 4 | The new event 21 or 40, 4 of 4 |
| At the old offset | Refused, 4 of 4 | The new event 20 or 39, 4 of 4 |
| After the old offset | Refused, 4 of 4 | The new event 21 or 40, 4 of 4 |
| At the old enqueued time | The new event 0, 4 of 4 | The new event 0, 4 of 4 |

- **Each refusal** had the condition `com.microsoft:argument-error`.
- **The starts that worked gave no warning that the hub was a new one.** A program that goes on from one of these saved numbers or offsets misses the new events before it. Here, the events of the two hubs could be told apart by their enqueued times and by their contents.

### Capture's files

- **The files of both hubs lay in the same folders.** Read in the order of their names, all old events of a partition came before the new ones, and the sequence number fell once, from 39 to 0.
- **All 180 events were in the files, each once.** Right after the deletion, the same 18 files of this hub were listed as before it. We saw 22 of its files in all, and none came again with other content.

[Decision 0097](../../docs/decisions/0097-capture-files-can-hold-two-histories.md) says what Spruit is designed to do with such files. This run didn't test that.

## A receiver that falls silent

Without owner levels (epochs), a partition allows five receivers in one consumer group. We opened five such receivers, each on its own connection. Then we checked that a sixth was refused. We closed the fourth, let a sixth in and closed it, and opened the fourth again. After that, all six tries of a sixth were refused. In every connection, the hub named an idle time of 120 seconds when it opened.

Next we interrupted the fifth receiver's connection, and tried to open a sixth. The other four stayed open until the end of the round.

**In four rounds, the fifth fell silent.** It was connected through a small relay on our computer. The relay kept both of its TCP connections open, and stopped passing anything on in either direction. The receiver had sent its last bytes to the hub about 20 seconds before that. We then tried to open a sixth every 10 seconds, one at a time.

| Round | Events on the partition | Last refusal | The first one that got in |
| --- | --- | --- | --- |
| 1 | One a second | 231 s | 241 s |
| 2 | None | 231 s | 241 s |
| 3 | One a second | 231 s | 241 s |
| 4 | None | 239 s | 249 s |

*Seconds since the silent receiver's last byte to the hub. The place became free at some moment between the two.*

- **The hub's last bytes reached the relay 240 seconds after the receiver's last ones had gone to the hub,** in all four rounds. That is twice the idle time that the hub had named, and it lies between the last refusal and the first receiver that got in. We didn't see the hub close the connection before the round ended.
- **It took about as long with events as without,** in two rounds each.
- **All 89 refusals after the relay had stopped** had the condition `amqp:resource-limit-exceeded`.

**In a fifth round, the relay closed its TCP connection to the hub,** without a goodbye in AMQP. The first try after that got in, 0.1 seconds later.

**What it means for a program:** if its connection goes silent and it opens a new receiver within those four minutes, its own old receiver can still take up one of the five places.

## Property types in Capture's files

We sent one event for each type, each to a partition of its own, and one without a property as a control. Two AMQP libraries received the same bytes for each, with the property as we had sent it.

| Sent | In the file |
| --- | --- |
| boolean true | `long` 1 |
| byte −5 | `long` −5 |
| short −30000 | `long` −30000 |
| ushort 65000 | `long` 65000 |
| uint 4000000000 | `long` 4000000000 |
| long 1099511627776 | `long` 1099511627776 |
| ulong 42 | `long` 42 |
| char `Z` | `string` `Z` |
| uuid `00000000-0000-0000-0000-00000000002a` | `string` with the same text |
| decimal128 12.5 | `string` `System.Decimal cannot be converted to an Avro type` |

[Spike A](spike-a.md#what-capture-stores) saw the same for each type.

## A sequence and a single value as the body

The body of an AMQP message can be data, a sequence or a single value. We sent one sequence and one value, and an ordinary event with data as a control:

| Body | In the file's `Body` |
| --- | --- |
| A sequence of the int 1, the string `a` and the double 1.5 | `00 53 76 c0 12 03 71 00 00 00 01 a1 01 61 82 3f f8 00 00 00 00 00 00` |
| The long 42 as a value | `00 53 77 81 00 00 00 00 00 00 00 2a` |

**That is the encoded AMQP section, with its descriptor, byte for byte as we sent it.** Spike A found encoded sections there too. The record has no field that says which kind of body it was.

## A hub set to `AvroDeflate`, once more

In the [Data Lake run](data-lake-run.md#a-hub-set-to-avrodeflate), a hub on a Premium namespace was set to `AvroDeflate` and wrote uncompressed files. This time it was a Standard namespace. We made the hub with the version `2023-01-01-preview` of Azure's interface, and Azure reported `AvroDeflate` as its setting.

**None of its 11 files was compressed:** their headers name the codec `null`. Six of them hold all 900 events that we sent, and five are empty. We still haven't seen a compressed file from Capture.

## What was run

- **Azure:** one Standard namespace with one throughput unit, in West US 2, with five hubs. Four had Capture, with windows of 60 seconds or 10,485,760 bytes and files for empty windows. The fifth, for the receivers, had none.
- **The programs** ran on a Linux x86-64 workstation outside Azure. They checked every message against a fixed list just before sending it.
- **The libraries:** Microsoft.Azure.Amqp 2.7.5 and AMQPNetLite.Core 2.5.5. The starts at saved places used the first, the receivers that were counted the second.

## What this does not show

- How soon a deleted hub's name can be used again, and whether another tier, or more time between the two hubs, changes anything.
- What Capture does if a hub is deleted while events aren't in its files yet. Here all were.
- What happens to a receiver's place if a cable is cut, or with receivers that have an owner level.
- A promise by the service: these are observations of one run.
