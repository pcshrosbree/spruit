# Premium run: the same events as on Standard, live and from Capture

> *On 24 December 2026 (UTC), 51 test events that a Standard namespace had stored before were sent once more, with the same bytes, to one small Premium namespace. **Premium delivered and stored every one of them as Standard had:** live over AMQP, in Capture's files, and for a Kafka consumer where there was a Standard record to compare with. Times, positions and other values that belong to a run differ, and [were not compared](#what-was-not-compared). **Capture did not stop** on any of the unusual values among them.*

The tools that made this run are not in the repository, and its raw records are not published, but for [three events](../../testdata/pairs/README.md), each as the message and in Capture's file. The events, the comparison and what it leaves out were fixed before the first event was sent.

## Results

**104 messages were sent: the 51 test events and 53 plain control events.** Each was accepted, was received exactly once by each reader, and is in Capture's files exactly once.

| Compared with Standard's saved record | Same | Different | Not known |
| --- | --- | --- | --- |
| The 51 test events | 51 | 0 | 0 |
| The 53 control events | 53 | 0 | 0 |

The control events repeat eight of the Kafka run's, each on two or more partitions.

- **Live over AMQP,** the bytes that were compared in each section were the same, with both Microsoft.Azure.Amqp and AMQPNetLite.Core. This is about the bytes received, not about the values that a library makes of them.
- **In Capture's files,** every field that was compared was the same in every record, and so was the writer schema of all 572 files. Two separately written decoders read the same from them.
- **Through Kafka,** the 12 test events that had been read through Kafka on Standard, and the controls, came out the same. The other 39 test events were read through Kafka here for the first time, so there was nothing to compare them with.

So for these events, what the [fidelity run](fidelity-run.md) and the [Kafka run](kafka-run.md) saw on Standard was seen on Premium too, the odd parts included. For example:

- In Capture's files, a list, a map and a described value were replaced by a text about an error.
- For the events sent through Kafka with a key, Capture's `SystemProperties` had no `x-opt-partition-key`, which AMQP readers got live as an annotation.
- Of two Kafka headers with the same name, AMQP readers and Capture got only the last.
- Two annotations arrived live with another time than was sent: 1 ms before year 1 became the first millisecond of year 1, and 1 January of the year 100000 became that of the year 10000.
- A body of two data sections was stored joined.

### Which events

| Test events | Number | From |
| --- | --- | --- |
| Test events from the fidelity run, including tests of different kinds of value, message fields, annotations named like fields and times outside the usual range | 39 | [Fidelity run](fidelity-run.md#event-by-event) |
| Test events from the Kafka run, including tests of Kafka keys and headers | 12 | [Kafka run](kafka-run.md) |

Values of the three kinds that have stopped Capture on Standard (`decimal32`, `decimal64`, and a character above U+FFFF) were not sent. Not every other event of those two runs was repeated.

### What was not compared

These values belong to a run, or follow from what else is on a partition or in a file, so they could differ. What was checked in their place:

| Left out | Checked instead |
| --- | --- |
| The values of the sequence number and of Kafka's offset | That they count the event's place on its partition, and that Kafka's offset, the live sequence number and Capture's `SequenceNumber` are equal |
| The value of the Event Hubs offset | Its type, and that Capture's is the live one |
| The value of the enqueued time | The types and the form of Capture's text. Live and in Capture's `x-opt-enqueued-time` it is the same to the millisecond; `EnqueuedTimeUtc` is that time cut to whole seconds |
| The value of `x-opt-sequence-number-epoch` | Its type |
| How many bytes these values take, and the length of the annotations with them | Nothing |
| The partition; the names of namespace, hub and files; a file's size and time; a record's place in its file; the time of arrival | Nothing |

For the 39 events without a Standard record from Kafka, the Kafka reading was not part of the comparison. Checked separately, their Kafka offsets and timestamps are the sequence numbers and enqueued times too.

One wrong expectation was put in on purpose, in a second comparison, and was reported. Capture's records were compared with Standard's once more by a second program, written separately, with the same result.

## What was run

- **The hub.** One Premium namespace with one processing unit, and one hub with 44 partitions and Capture every 60 seconds, empty files included.
- **44 partitions.** Azure accepted them for this hub. Kinds of value that Standard had stored side by side shared a partition. Every rarer value had one of its own, except that the hub put the event with a partition key on one of these.
- **Eight groups, the ordinary events first.** After each group, a control event went to every partition that the group's events had named, and to one that got nothing else. The next group was sent only when Capture's files held all of these and, in the first group, the event whose partition the hub had chosen. That took 36 to 77 seconds after the last control was sent.
- **The Kafka client** was librdkafka 2.16.0, through confluent-kafka 2.16.2 for Python, with its retries off.
- **The AMQP libraries** were Microsoft.Azure.Amqp 2.7.5 and AMQPNetLite.Core 2.5.5.
- **The machine.** A Linux x86-64 workstation, not in Azure.

## What this does not show

- **That Capture never stops on Premium,** or never on one of these values. Each test event was sent once.
- Whether the three kinds of value that stopped Capture on Standard do so on Premium.
- The Dedicated tier, other regions, geo-replication, large events or load.
- Other clients than the ones named here.

Two limits of the method:

- **Capture's files were waited for up to ten minutes after each group.** Files that came during the very last look would still have counted. No group came near that limit.
- **An event was found in each reading by its content or, where that doesn't tell, by its place on its partition.** A received message that can't be decoded could have shifted the places after it, and those events would then have been reported as different. There was none.
