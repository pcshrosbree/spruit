# Kafka run: events sent through Kafka, live and from Capture

> *On 23 December 2026, 24 events were sent once to one Standard hub: ten through its Kafka endpoint, 13 over AMQP and one over HTTPS. Each was read through Kafka, live over AMQP, and from Capture's files.
> **Capture stored the time in milliseconds for every event,** the ten sent through Kafka included, as [decision 0037](../../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md) requires.
> **For the seven events sent through Kafka with a key, it left out the annotation `x-opt-partition-key`,** which AMQP readers get live.*

The tools that made this run are not in the repository, and its raw records are not published. The test events and their expected results were fixed before the first event was sent.

## Results

All 24 events were accepted. The final read through Kafka, the final read with each of two AMQP libraries, and Capture's files each hold every event exactly once. Fifteen are test events; the other nine are plain AMQP events, sent last to show whether Capture was still writing.

These held for all 24:

- **`x-opt-enqueued-time` is in Capture's record,** as a `long` equal to the live time. The one published sample of events sent through Kafka that we know, [from 2019](https://markobigdata.com/2019/08/08/capturing-messages-in-event-hubs-to-blob-storage/), does not have it. Why is not known.
- **`Offset` and `SequenceNumber` in Capture equal the live ones.**
- **`EnqueuedTimeUtc` is the live time cut to whole seconds,** with no leading zero in the hour: `12/23/2026 7:28:11 PM`.
- **The Kafka offset is the sequence number,** not the Event Hubs offset. The first event of a partition has 0 for both. The other 13 tell them apart: the third event of one partition has the Kafka offset 2, the sequence number 2 and the Event Hubs offset 280.
- **The Kafka timestamp is the enqueued time.** Its type is `LogAppendTime` for events sent through Kafka, and `CreateTime` for those sent over AMQP or HTTPS.
- **Both AMQP libraries received the same bytes,** and two separately written decoders read the same from Capture's files.
- **All 48 Capture files have the same writer schema,** one of the two that decision 0037 accepts. It allows `null` as a property's value, which two of the events use.

### The key

| Sent | Annotations live over AMQP | In Capture's `SystemProperties` | To a Kafka consumer |
| --- | --- | --- | --- |
| Through Kafka, with a key (seven events) | `x-opt-kafka-key`, binary, and `x-opt-partition-key`, a string | **Only `x-opt-kafka-key`,** as `bytes` | The key |
| Through Kafka, without a key (three events) | Neither | Neither | A null key |
| Over AMQP, with a partition key (one event) | `x-opt-partition-key`, a string | The same | The partition key **as the record's key,** and no `x-opt-partition-key` header |

- **So an event sent through Kafka with a key has `x-opt-partition-key` from one origin only.** One other annotation is live only, `x-opt-sequence-number-epoch`, but that holds for every event, however it was sent. What Spruit does about the partition key is for the event model ([#16](https://github.com/pcshrosbree/spruit/issues/16)).
- **Of the two annotations, only `x-opt-kafka-key` keeps the key's bytes.** The key `ff fe 00 80` is not valid UTF-8. In `x-opt-partition-key` it became U+FFFD, U+FFFD, U+0000, U+FFFD, so different keys can give the same text.
- **An empty key is not a null one.** Live, `x-opt-kafka-key` is empty binary and `x-opt-partition-key` an empty string; Capture has the first, as empty `bytes`. With a null key, neither is there.

### Values and headers sent through Kafka

| Sent | Live over AMQP | In Capture |
| --- | --- | --- |
| A null value | No body section | A `null` body |
| An empty value | An empty data section | Empty `bytes` |
| A header with a value | An application property with a binary value | `bytes` in `Properties` |
| A null header, and an empty one | Null, and empty binary | `null`, and empty `bytes` |
| Two headers with the same name, `one` and then `two` | **Only `two`** | **Only `two`** |
| A header named `x-opt-partition-key` with the value `mine`, beside the key `key-10` | The application property has `mine`, and the annotation of the same name has `key-10` | `mine` in `Properties`; the annotation is left out |

The encoded maps themselves, live and in Capture, hold only `two`, so no decoder hid the other. A Kafka consumer received all of these as they were sent, both headers of the same name included.

### Events sent another way, read through Kafka

- **AMQP application properties became headers that hold AMQP's own encoding,** with its type mark in front. From an event with four of them: the string `hello` is `a1 05 68 65 6c 6c 6f`, the binary `ff 00` is `a0 02 ff 00`, the `int` 1234 is `71 00 00 04 d2`, and null is `40`.
- **Two headers of the HTTPS request became application properties:** our own, `n: 1234`, and `x-ms-retrypolicy: NoRetry`, which we had sent as an instruction to the service. The first is an `int` live and a `long` in Capture, the second a string in both. A Kafka consumer gets both in AMQP's encoding.

### Against the expected results

The comparison of the 15 test events reported 24 differences and one name that was not expected. It was left as it came out:

| Reported | Lines | Cause |
| --- | --- | --- |
| `EnqueuedTimeUtc` | 15 | **A wrong expectation of ours:** the script expected a leading zero in the hour. The times agree |
| `x-opt-partition-key` not in Capture | 7 | The finding above |
| One reading from this run | 2 | Not reported here |
| `x-ms-retrypolicy` in Capture | 1 | The name that was not expected: a header of our HTTPS request |

One wrong expectation was also put in on purpose, in a second comparison, and was reported.

## What was run

- **The hub.** One Standard namespace with one throughput unit, and one hub of 12 partitions with Capture every 60 seconds, empty files included.
- **Two rounds.** Two events through Kafka and one over AMQP went first, and were read all three ways before the others were sent.
- **Partitions.** The events named their partitions, except the one with an AMQP partition key. Seven of the events sent through Kafka, and the HTTPS event, each had a partition of their own, where only a plain AMQP event followed.
- **The Kafka client** was librdkafka 2.16.0, through confluent-kafka 2.16.2 for Python, with its retries and its idempotent producer off. Retries were off so that no event could be sent again after an unclear answer: a second copy could have been taken for something that Capture did. The idempotent producer needs retries, so it was off too, as it is by default in this client.
- **The AMQP libraries** were Microsoft.Azure.Amqp 2.7.5 and AMQPNetLite.Core 2.5.5.
- **One partition got no event.** With both AMQP libraries, reads of it ended early, as reads of other partitions had while those were still empty.
- **The machine.** A Linux x86-64 workstation, not in Azure.

## What this does not show

- Other Kafka clients and their default settings, batches, compression, transactions and the idempotent producer.
- Whether Kafka and AMQP senders put the same key on the same partition: the Kafka events named theirs.
- Other tiers and regions. Each test event was sent once. The [Premium run](premium-run.md) has since repeated most of them on Premium, and what was received and stored matched.
- Capture files written earlier, such as those of 2019.
