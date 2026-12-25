# Spike A results: real Capture files

> *First look at real Capture files, 17 and 18 December 2026, on one set-up. There, a
> blob's name was the start of its window, not its end. `EnqueuedTimeUtc` has whole seconds only. Capture changes
> some property values without an error: types collapse, a large unsigned value wraps
> negative, and some values become an error text. Three probe events, holding a `decimal32`, a
> `decimal64` and a character outside the basic plane as an application property, each stopped
> Capture for their partition for as long as it was watched. The questions still open are in
> [#10](https://github.com/pcshrosbree/spruit/issues/10).*

These are observations from one set-up over about seven hours, at low load, plus two later
runs on 18 December: a rerun of an SDK probe, and a probe run from 19:07 to 20:35 UTC. A largest value seen is
not a bound. The questions come from [Platform facts](../../docs/design/platform-facts.md) and
[the per-partition reader](../../docs/design/reader.md); the summary that the design uses is in
[Platform facts, "Observed in the spikes"](../../docs/design/platform-facts.md#observed-in-the-spikes).

## Set-up and machine

- **Azure:** the set-up in [`phase1.json` at the time of these runs](https://github.com/pcshrosbree/spruit/blob/3b51ee2f8062d888e7c6a3a1f353f9b9eb1a4465/spikes/setup/phase1.json): a Standard namespace
  with one throughput unit; Capture as Avro every 300 seconds or 100 MB, to a storage account
  with shared-key access off. Hubs `spikes` (4 partitions), `seam` (2 partitions, 1-hour
  retention) and `quiet` (2 partitions, writes empty windows).
- **Temporary hubs,** for the last probe run only and not in that template: three hubs in
  the same namespace, called A, B and C below, with 32 partitions each, Capture every 60
  seconds, and empty windows written. They were deleted after the run.
- **Producer:** [`producer/producer.py`](../producer/producer.py) in its container, started as
  [the README](../README.md#running-the-tools) shows: about one
  event a second to `spikes`, one every 5 seconds to `seam`, one every 10 seconds to `quiet`
  partition 0, and a burst to `quiet` partition 1 at start-up and every 3 hours. Until 22:21 UTC
  on 17 December an earlier version ran, from 21:07: it had no `quiet` hub (added at 22:19) and
  no `p-long` property. The first fetch below spans both versions; every run after 22:21 used
  this one, apart from a change to its log lines.
- **Machine:** a Linux x86-64 workstation. Python 3.12 in the producer's image, with the
  packages in [`requirements.txt`](../requirements.txt); .NET SDK 11.0.101 for the .NET probe.
- **Times** are UTC. Blob folders are named by the time they were fetched.

## Runs

Commands run from the repository root. `fetch_capture.py OUT` writes a new folder named by the
fetch time under `OUT`; `FOLDER` is the folder of the fetch on the same row, or, where the row
has no fetch, of the row above. `CAPTURE-FOLDER` is the 00:40 fetch. Only the fetch, the probes
and the .NET probe contact Azure; the other tools read local files. In the last three rows,
every command contacts Azure; `HUB-PREFIX` is the common start of the temporary hubs' names,
and `MANIFEST` is the file that the send of the row above wrote.

| When (UTC) | What | Command |
| --- | --- | --- |
| 17 Dec 22:32 | Fetch the first 106 blobs (21:07–22:32), read-only | `python spikes/capture/fetch_capture.py OUT` |
| 17 Dec 22:35 | Decode them, check what they contain | `python spikes/capture/avro_dump.py FOLDER`, then `python spikes/capture/capture_findings.py FOLDER` and `python spikes/capture/capture_boundary.py FOLDER` |
| 17 Dec 22:40 | Cross-check the decoding against `fastavro` 1.14.0 | `python spikes/capture/cross_check.py FOLDER` |
| 17 Dec 22:39, 22:43 | Probes to `quiet` partition 0: one event per extra property type, then the AMQP sections | `python spikes/live/probe_once.py`, `python spikes/live/probe_header.py` |
| 17 Dec 22:47 | Fetch again (132 blobs); check every file's writer schema; read what Capture stored for the probes | `python spikes/capture/fetch_capture.py OUT`, then `python spikes/capture/show_schema.py FOLDER` and `python spikes/capture/probe_results.py FOLDER` |
| 18 Dec 00:40 | Fetch again (308 blobs); measure enqueue-to-blob time | `python spikes/capture/fetch_capture.py OUT`, then `python spikes/capture/blob_lag.py FOLDER` |
| 18 Dec 03:30 | Read `quiet` partition 0 live (events enqueued 22:38–22:45 on 17 December; sequence number 109 left out, because the Python SDK cannot receive it: see [What the SDKs did](#what-the-sdks-did)) and compare with what was sent and what Capture stored | `python spikes/live/probe_live.py OUT 2026-12-17T22:38:00Z 2026-12-17T22:45:00Z 109`, then `python spikes/live/compare_live.py CAPTURE-FOLDER OUT 2026-12-17T22:38:00Z 2026-12-17T22:45:00Z 109` |
| 18 Dec 03:35 | Start the Python SDK just before, at and after event 109 | `python spikes/live/probe_poison.py 108 109 110` |
| 18 Dec 03:48 | A second client: send the same kinds of value from .NET to `quiet` partition 0, then read back the .NET-sent events (sequence 1939–1960) and the Python-sent window 98–154 in two ranges, 98–112 and 114–154, around event 113, which the .NET SDK cannot receive | `dotnet run --file spikes/dotnet-probe/probe.cs -- send quiet 0 RUN-ID`, then `dotnet run --file spikes/dotnet-probe/probe.cs -- receive quiet 0 FROM TO` for each range |
| 18 Dec 03:54 | Fetch again; read what Capture stored for the .NET-sent events | `python spikes/capture/fetch_capture.py OUT`, then `python spikes/capture/probe_results.py FOLDER` |
| 18 Dec 07:05 | Start the Python SDK before, at and after events 109 and 1950, counting every delivery | `python spikes/live/probe_poison.py 108 109 110 1939 1950 1951` |
| 18 Dec 19:07 | A burst of 97 probe events to `quiet` partition 1: 94 accepted, 3 failed. Each event put one value in one place (an application property, a message annotation, or an id of the properties section), except the one clash probe, which set `subject` both as an annotation and in the properties section. Capture wrote no blob for the partition afterwards, so the fetch that followed held none of the 97: see [Values that stopped Capture](#values-that-stopped-capture) | `python spikes/live/probe_matrix.py send quiet 1 RUN-ID`, then `python spikes/capture/fetch_capture.py OUT` |
| 18 Dec 20:26–20:28 | The 91 accepted probes again (the 94 less 3 controls), each alone on one partition of the three temporary hubs. Partition 0 of each hub got a plain-string control, and two partitions got nothing | `python spikes/live/bisect_send.py send HUB-PREFIX RUN-ID` |
| 18 Dec 20:35 | List the temporary hubs' blobs (1,227); download the 843 created since the sends began; decode them and judge each partition | `python spikes/live/bisect_read.py fetch MANIFEST OUT` |

The tools of the last three rows, `probe_matrix.py`, `bisect_send.py` and `bisect_read.py`,
are added in a follow-up pull request, with a one-event reproducer of the stall,
`repro_capture_stall.py`, which was not used for these results. Their commands are written
here as they will be.

The cross-check found the values of every field of all 6,799 records in the first 106 blobs
equal, once each library's union tags were set aside. Run against a copy of the reader with one
fault planted (doubles read big-endian), it reported 6,788 mismatches, so the comparison can
fail. Which union branch each value was stored under, which the type tables below rely on, comes
from the spike's own reader and the files' writer schema, not from this cross-check.

In the last run, each partition was judged from the creation times of its blobs. With END the
end of the partition's send:

- **healthy:** a blob of the partition was created more than 210 seconds after END;
- **stopped:** its newest blob was created no later than 30 seconds after END, while its
  hub's control partition, and in hub C the two idle partitions too, each had 3 or more
  blobs created more than 150 seconds after END.

Of the 91 partitions, 88 were healthy and 3 had stopped. Each of the 88 probes was found in a
blob of its own partition. None was healthy and missing: Capture never left an event out and
carried on.

## Blob names and windows

From the first 106 blobs, about 6,800 events over about 85 minutes:

- A blob's name is the start of its window, truncated to the whole second. No event was
  enqueued before its blob's name.
- Consecutive names of a partition are 300 seconds apart, and each blob was created 300 to 302
  seconds after its name.
- Windows do not end on a whole second. 18 events enqueued between 0.007 and 0.7 seconds after
  the next blob's name were in the earlier blob. The largest, 0.681 seconds, is the largest seen,
  not a limit. A later run saw [0.999 seconds](capture-files-run.md#where-a-window-ends).
- In the 97 pairs of consecutive non-empty blobs of a partition, no pair overlapped and none
  left a gap in sequence numbers.
- The codec was `null` (no compression). A 200,000-byte event was stored whole in one record.
- With `skipEmptyArchives` off, the one empty-window file seen in these runs was 508 bytes: the header
  and one block of zero records, named like any other window.
- A later run shows [how Capture names several blobs of a partition with the same
  second](capture-files-run.md#several-files-with-the-same-second).

## Formats

- `EnqueuedTimeUtc` is a string such as `12/17/2026 10:21:14 PM`: month first, a 12-hour clock,
  whole seconds, truncated.
- `SystemProperties` holds `x-opt-enqueued-time`, a `long` of milliseconds since the Unix epoch.
  It matched the string to the second in every event. `x-opt-partition-key` is there when a
  partition key was used.
- `Offset` is a string of decimal digits.
- The 132 files of the fetch at 22:47 UTC on 17 December all had one writer schema, checked
  file by file. It has the six fields of
  [the documented schema](../../docs/design/platform-facts.md#avro-record-schema), with one
  difference: the union of `Properties` values has a fifth member, `null`. No later fetch had its
  whole schema compared file by file in this way.
- A narrower check was made on the 843 files downloaded from the temporary hubs at 20:35 UTC
  on 18 December, 91 of them holding records. Only the two value unions were read, file by
  file, with the spike's Avro reader, and they were the same in every file: `Properties`
  values are `long`, `double`, `string`, `bytes` or `null`; `SystemProperties` values are
  `long`, `double`, `string` or `bytes`, with no `null`. The rest of the schema was not
  compared in those files.

## What Capture stores

| Part of the message | In the Capture record |
| --- | --- |
| Data body | Its bytes. An empty data body is zero-length `bytes`, not `null` |
| AMQP value or sequence body | The encoded AMQP section, descriptor included (`00 53 77 …`, `00 53 76 …`) |
| Application properties | Kept, with the type changes in the next table |
| Sequence number, offset, enqueued time | Record fields, plus `x-opt-enqueued-time` in `SystemProperties` |
| Partition key, and the message annotations the sender set | In `SystemProperties`, with the same type changes. Not every annotation the hub adds is kept: see `x-opt-sequence-number-epoch` below |
| A message annotation whose value is null | Absent: `SystemProperties` has no entry for its key |
| A message annotation named like a field of the properties section (`subject` was probed) | Stored under that name, as the field would be. When the properties section sets the field too, the decoded map gives the properties section's value. The spike's reader keeps one value for a repeated key, so whether the encoded map holds the key twice was not seen |
| Properties section (message id, correlation id, content type and encoding, subject, to, reply-to, user id, creation and absolute expiry times, group id and sequence, reply-to group id) | In `SystemProperties` under hyphenated names; times as strings. The message id and the correlation id are stored as strings whatever AMQP type was sent: see the id table below |
| Header, footer, delivery annotations | Absent |

Annotations and the properties section share one map, so only their names tell them apart.

Application property values, as sent and as stored. The last column says how the type that was
sent is known: **.NET sent** means the .NET SDK sent that type itself; **.NET read** means the
Python SDK sent it and the .NET SDK read it back with that exact type; **Python only** means
the row rests on the Python SDK's sending alone, until a second client confirms it. **Bytes
checked** is for the probes of 19:07 to 20:28 on 18 December: the Python SDK sent the value,
and before sending, the probe checked the AMQP constructor byte of the value in the encoded
event. For `decimal32`, `decimal64` and a character the probe wrote the value's bytes itself,
because the SDK has no encoder for them. No second client has read these values back.

| Sent | Stored | Type confirmed by |
| --- | --- | --- |
| byte, short, int, long, and their unsigned forms; boolean | `long` (a boolean as 1 or 0) | .NET sent |
| unsigned 64-bit above the signed maximum, 2^63 + 5 | `long` −9223372036854775803: wrapped, the value changed | .NET sent and .NET read |
| float | `double` | .NET sent and .NET read |
| double | `double` | .NET sent |
| timestamp, UUID, character | `string` | .NET sent |
| symbol | `string` | Python only |
| string, binary, null | `string`, `bytes`, `null` | .NET sent |
| decimal128 (.NET's `decimal`) | a `string` holding an error text: `System.Decimal cannot be converted to an Avro type` | .NET sent and .NET read |
| list (AMQP does not allow it as an application property value) | a `string` holding an error text naming the .NET type | .NET read |
| map (likewise not allowed) | a `string` holding an error text naming the .NET type | Python only |
| .NET `DateTimeOffset`, `TimeSpan`, `Uri` (sent as AMQP described types) | a `string` holding an error text: `DescribedType cannot be converted to an Avro type` | .NET sent |
| float 0.1 (bits `3dcccccd`) | `double` 0.10000000149011612 (bits `3fb99999a0000000`): widened, not rounded through decimal text | Bytes checked |
| float NaN (bits `7fc00000`) | `double` NaN (bits `7ff8000000000000`) | Bytes checked |
| float +0, −0, +infinity, −infinity | `double` 0.0, −0.0, infinity, −infinity: the sign of zero is kept | Bytes checked |
| double 0.1, NaN (bits `7ff8000000000000`), +0, −0, +infinity, −infinity | `double`, the same bits | Bytes checked |
| unsigned 64-bit 0, and 2^63 − 1 | `long` 0, and 9223372036854775807 | Bytes checked |
| unsigned 64-bit 2^63, and 2^64 − 1 | `long` −9223372036854775808, and −1: wrapped, the value changed | Bytes checked |
| boolean false | `long` 0 | Bytes checked |
| character U+00E9 | `string`, that one character | Bytes checked |
| string of U+00E9 and U+1F600; an empty string | `string`, unchanged | Bytes checked |
| empty binary | zero-length `bytes` | Bytes checked |
| timestamp −14182940000 ms (20 July 1969) | `string` `1969-07-20T20:17:40.0000000Z` | Bytes checked |
| timestamp 253402300800000 ms (1 January 10000) | `string` `9999-12-31T23:59:59.9999999`, with no `Z`: clamped, the value changed. The event was stored | Bytes checked |
| string, and symbol, `spruit-probe cannot be converted to an Avro type` | `string`, the same text | Bytes checked |
| array of int {1, 2} (likewise not allowed) | a `string` holding an error text: `System.Int32[] cannot be converted to an Avro type` | Bytes checked |
| `decimal32` 12.5; `decimal64` 12.5; character U+1F600 | Nothing: Capture wrote no further blob for the partition while it was watched. See [Values that stopped Capture](#values-that-stopped-capture) | Bytes checked |

Every one of these sends succeeded. Where a value was replaced, the record holds only the error
text in its place; where a type changed or a value wrapped or was clamped, the record shows no
sign of it, apart from the clamped timestamp's missing `Z`.
The original AMQP type cannot be recovered from the record.

Selected exact stored values, read with `probe_results.py` from the 03:54 fetch on 18 December
(from the 38 probe events, sent by both clients):

| Sent | Stored exactly |
| --- | --- |
| timestamp (a .NET `DateTime`) | `string` `2026-12-18T03:48:48.6900000Z`: ISO 8601, seven fractional digits, `Z`; the milliseconds are kept |
| UUID | `string` `00000000-0000-0000-0000-00000000002a`: lowercase, with hyphens |
| character `Z` | `string` `Z` |
| boolean true | `long` 1 |
| symbol `sym` | `string` `sym` |
| unsigned 64-bit 2^63 + 5 | `long` −9223372036854775803 |
| float 1.25 | `double` 1.25 |
| decimal128 | `string` `System.Decimal cannot be converted to an Avro type` |
| described type (`DateTimeOffset`, `TimeSpan`, `Uri`) | `string` `Microsoft.ServiceBus.Messaging.Amqp.Encoding.DescribedType cannot be converted to an Avro type` |
| list | `string` ``System.Collections.Generic.List`1[[System.Object, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089]] cannot be converted to an Avro type`` |
| map | `string` `Microsoft.ServiceBus.Messaging.Amqp.Encoding.AmqpMap cannot be converted to an Avro type` |

Every error text seen ends in a space and then `cannot be converted to an Avro type`. In `SystemProperties`, the
annotation types probed were stored the same way: an integer as `long`, a boolean as `long`
1, a timestamp in the same string form and bytes as `bytes`. Of the properties section,
`creation-time` and `absolute-expiry-time` are ISO 8601 strings with seven fractional digits,
`group-sequence` is a `long` and `user-id` is `bytes`. A string annotation, the string ids and
`content-type`, sent as an AMQP symbol, were stored as strings.

Message annotations, from the probes of 20:26 to 20:28 on 18 December. The annotation's key
was `x-opt-spruit-value`, except in the two `subject` rows. The second of those is the one
probe that set a value in two places. Every row: bytes checked.

| Sent | Stored in `SystemProperties` |
| --- | --- |
| ubyte 200; byte −5; ushort 65000; short −30000; uint 4000000000; long 1099511627776 | `long`, the same value |
| symbol `sym` | `string` `sym` |
| UUID `00000000-0000-0000-0000-00000000002a` | `string`, the same text: lowercase, with hyphens |
| float and double 0.1, NaN, +0, −0, +infinity, −infinity | As for application properties, bit for bit |
| unsigned 64-bit 0, 2^63 − 1, 2^63, 2^64 − 1 | As for application properties: `long` 0, 9223372036854775807, −9223372036854775808, −1 |
| boolean false | `long` 0 |
| character U+00E9 | `string`, that one character |
| string of U+00E9 and U+1F600; an empty string; empty binary | Unchanged |
| timestamp −14182940000 ms; timestamp 253402300800000 ms | `string` `1969-07-20T20:17:40.0000000Z`; `string` `9999-12-31T23:59:59.9999999`, with no `Z` |
| null | Absent: no entry for the key |
| decimal128 12.5 | `string` `System.Decimal cannot be converted to an Avro type` |
| list [1, 'a'] | `string` ``System.Collections.Generic.List`1[[System.Object, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089]] cannot be converted to an Avro type`` |
| map {'k': 1} | `string` `Microsoft.ServiceBus.Messaging.Amqp.Encoding.AmqpMap cannot be converted to an Avro type` |
| array of int {1, 2} | `string` `System.Int32[] cannot be converted to an Avro type` |
| string, and symbol, `spruit-probe cannot be converted to an Avro type` | `string`, the same text |
| key `subject`, string `from-annotation`; the properties section sets no subject | `subject` is `from-annotation` |
| key `subject`, string `from-annotation`; the properties section's subject is `from-properties` | The decoded map gives `subject` as `from-properties`. The reader keeps one value for a repeated key, so a second entry in the encoded map would not have shown |

Three annotation values are missing from this table: a `decimal32` 12.5, a `decimal64` 12.5
and the character U+1F600. Their sends failed in the 19:07 burst and were not repeated in
the later run. The probe recorded only that each send failed, not why, so whether the hub
refused the events is not known, and nor is what Capture stores for them.

The message id and the correlation id, from the same probes of 20:26 to 20:28. Each row was probed for
`message-id` and for `correlation-id`, with the same result. Every row: bytes checked.

| Sent | Stored in `SystemProperties` |
| --- | --- |
| unsigned 64-bit 42; 0; 2^63 − 1 | `string` `42`; `0`; `9223372036854775807` |
| unsigned 64-bit 2^63; 2^64 − 1 | `string` `9223372036854775808`; `18446744073709551615`: not wrapped |
| UUID `00000000-0000-0000-0000-0000000000a1` | `string`, the same text: lowercase, with hyphens |
| binary `01 02 03`; empty binary | `string` `010203`; an empty string |
| an empty string; `spruit-probe cannot be converted to an Avro type`; a string of U+00E9 and U+1F600 | `string`, unchanged |

So the stored form does not show which type was sent: empty bytes and an empty string were
both stored as an empty string. The bytes probed have no letters among their hexadecimal
digits, so the case Capture uses for them was not seen.

## Values that stopped Capture

Three probe events each stopped Capture for their partition, for as long as it was watched.
Each held one value as an application property: a `decimal32`, a `decimal64`, and the
character U+1F600, which is outside the basic plane (code points up to U+FFFF). The hub
accepted each event. One value of each type was probed, so this says nothing certain about
the types as a whole. All five rows are partitions of temporary hub C.

| Partition | Sent (the value's bytes) | Send, UTC | Blobs created, UTC |
| --- | --- | --- | --- |
| 16 | `decimal32` 12.5 (`74 32 00 00 7d`) | 20:27:54.309–20:27:55.390 | One a minute from 20:22:43 to 20:27:43, all empty; none after |
| 17 | `decimal64` 12.5 (`84 31 a0 00 00 00 00 00 7d`) | 20:27:55.401–20:27:56.470 | The same |
| 18 | character U+1F600 (`73 00 01 f6 00`) | 20:27:56.480–20:27:57.540 | The same |
| 15 and 19, the neighbours | a timestamp annotation; a null annotation | 20:27:53.217–20:27:58.629 | One a minute from 20:22:43 to 20:34:43; the blob created at 20:28:44 holds the event |
| 0 and 30, a control and an idle partition | a plain string; nothing | | One a minute from 20:22:43 to 20:34:43 |

The blobs were listed at 20:35:09, about 7 minutes after the three sends; that is as long as
these three partitions were watched. An empty file was 508 bytes.

- **On hub `quiet`, partition 1,** the burst of 19:07:08 held all three values among its 94
  accepted events. No blob was created for partition 1 after 19:02:42, at checks up to 22:07
  (over three hours), although that hub writes empty windows. Later ordinary events did not
  restart it: the hub's last sequence number on partition 1 rose to 273 by 19:42.
- **The bytes are valid AMQP 1.0.** Decoded independently of the probe, the two decimals are
  125 × 10⁻¹ in the binary integer encoding, and the character is the code point U+1F600 in
  UTF-32BE.
- **The character U+00E9** (`73 00 00 00 e9`) was stored as a string.
- **As message annotations** the same three values failed to send in the burst. The reason
  was not recorded.
- **Not known:** whether other values of these types do the same; where between U+00E9 and
  U+1F600 the boundary lies; what restarts Capture, since nothing has been tried; and what
  Capture writes for the partition if it restarts.

The replaced and wrapped values, and the stall, are reported to Microsoft.

## Sent, live and Capture

56 events of `quiet` partition 0, enqueued 22:38–22:45 on 17 December, were read live with the
Python SDK and compared with their Capture records:

- Offsets, millisecond enqueued times and data bodies were the same in every event compared.
- Value and sequence bodies came back live as decoded values and are stored in Capture as AMQP
  section bytes, so they were not compared automatically. Four of them were compared by hand
  and held the same content; the rest were not compared.
- The footer and a delivery annotation set by the sender were delivered live and are absent
  from Capture. So is the hub's own annotation `x-opt-sequence-number-epoch`, delivered live
  as −1.
- The header fields the sender set (durable, priority) were absent from both the decoded live
  message and Capture; where they were lost is not known.

The live column is what one SDK decodes, which hides AMQP integer widths. The exact wire types
of what the hub delivers need a receiver that reads the raw sections, proposed in
[#33](https://github.com/pcshrosbree/spruit/issues/33) as an addition to
[spike D](https://github.com/pcshrosbree/spruit/issues/13).

None of the probes of 19:07 to 20:28 on 18 December was read back live.

## What the SDKs did

Three probe events could not be received by one of the two clients. Each is reported upstream;
the reports give the code-level causes.

| Event (`quiet` partition 0) | Client | What happened |
| --- | --- | --- |
| 109, a decimal application property, Python-sent | Python, `azure-eventhub` 5.15.1 | Started at 108, the receiver delivered 108 27 times in 30 seconds and nothing after it; started at 109, it delivered nothing; started at 110, it read on until 1950. Each stalled read logged 85 to 88 AMQP link attachments in 30 seconds, against 7 for a clean read, and nothing reached the error callback ([azure-sdk-for-python#50470](https://github.com/Azure/azure-sdk-for-python/issues/50470)) |
| 1950, an AMQP character property, .NET-sent | Python, `azure-eventhub` 5.15.1 | The same around 1950: started at 1939, it delivered 1939 to 1948 twice each, 1949 28 times in 30 seconds, and nothing after; started at 1950, nothing; started at 1951, it read normally (same issue) |
| 113, a map application property, Python-sent | .NET, `Azure.Messaging.EventHubs` 5.12.2 | The read threw a `SerializationException`; with prefetch on, the batch around it failed too ([azure-sdk-for-net#65781](https://github.com/Azure/azure-sdk-for-net/issues/65781)) |

The .NET-sent decimal, 1949, was received by both clients. What Capture stored for these
events is in the tables above. Capture's replacement of some application property values with
error text was reported in the .NET SDK's tracker, which closed the report because Capture is part
of the Event Hubs service, not the client library
([azure-sdk-for-net#65782](https://github.com/Azure/azure-sdk-for-net/issues/65782)); the question
is now on
[Microsoft Q&A](https://learn.microsoft.com/en-us/answers/questions/6107958/is-event-hubs-capture-expected-to-replace-some-app).

## From enqueue to blob

Blob creation time minus the event's millisecond enqueued time, 21:07 to 00:40 UTC, low load:

| Hub | Events | Min | Median | p90 | p99 | Max |
| --- | --- | --- | --- | --- | --- | --- |
| `quiet` | 857 | 1.3 s | 145.5 s | 268.6 s | 298.4 s | 300.6 s |
| `seam` | 2,456 | 1.3 s | 150.8 s | 270.1 s | 297.9 s | 300.5 s |
| `spikes` | 14,400 | 0.2 s | 149.1 s | 270.1 s | 297.3 s | 301.2 s |

Percentiles are nearest-rank. Blob creation times have whole-second resolution and enqueued
times millisecond resolution, so each lag is good to about a second; the tenths only carry the
arithmetic.

The times spread evenly over the 300-second window. This is when the blob was created, not when
a reader could first list and read it.

## Not yet observed

A window closed by its size limit; backfill after a storage outage; behaviour over several days;
a custom name format; a ranged read of a blob's start; a deflate-coded blob; and an idle
partition over hours. [#10](https://github.com/pcshrosbree/spruit/issues/10) tracks them.

From the probes of 18 December, also not yet observed: what restarts Capture after it has
stopped, and what it then writes; a `decimal32`, a `decimal64` or a character outside the
basic plane as a message annotation; a second value of each of those types; a bytes id whose
hexadecimal form has letters; a NaN with a payload; a timestamp before year 1, or further
past year 9999 than 1 January 10000; and a symbol and a map from a second client.
