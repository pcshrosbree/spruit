# Telemetry

> *Spruit reports what one partition's reader is doing through metrics, log events and spans, under names that both languages share. An
> application receives them by listening; nothing is recorded for each event, and no property key, property value or event body is ever
> reported.*

> **Status:** design; not implemented yet. [Decision 0030](../decisions/0030-telemetry-interfaces-and-names.md) settles the
> interfaces and the rules. This page covers one partition. Telemetry for partition groups and the coordinator is designed with stage 4
> of the [roadmap](../../ROADMAP.md).

## Rules

1. **Spruit emits; the application listens.** No Spruit setting turns telemetry on. Rust metrics go to whatever the application hands
   the reader.
2. **One list of names for both languages.** This page holds it until the readers emit telemetry. The names then move to
   [the specification](../../spec/README.md), in the same change as both implementations, and golden cases can check the counts.
3. **No call for each event.** Counts of events and bytes add to a plain local integer, published once per batch. Everything else is
   published when it happens, such as a switch, a gap, a finished request or the end of a wait, since no batch may follow it. How the
   counts of decision 0019 are published is settled with the first implementation ([below](#counts-of-decision-0019)).
4. **Never reported,** in a metric, a log event or a span: a property key, a property value, an event body, a partition key, a message
   id, a token, a connection string or a signed URL.
5. **Labels are few and come from closed lists,** apart from the names of the namespace, hub and partition. An error is reported by its
   kind, never by its message, because a message can carry a URL or a name. A sequence number may appear in a log event or a span, never
   as a metric label.
6. **Telemetry never changes the stream,** and never makes a request of its own to the hub or to storage. Code that the application
   supplies, such as a Rust metrics implementation or an `EventListener`, runs on the reader's path, so it must be quick and must not fail.

## Interfaces

| | .NET | Rust |
| --- | --- | --- |
| Metrics | `Meter` | An interface in `spruit-core`, handed to the reader; an optional crate connects it to `opentelemetry` |
| Log events | `EventSource`; an optional package passes them on to `ILogger` | `tracing` events |
| Spans | `ActivitySource` | `tracing` spans |

- **Source names:** `Spruit.EventHubs` for the .NET meter, activity source and event source, and `spruit_eventhubs` for the Rust
  `tracing` target. An application subscribes by that name.
- **The Rust metrics interface** has the contract that decision 0030 gives. Its types are not designed yet. Gauge values cross it as
  `f64`, which holds every whole number up to 2^53 exactly.
- **Spruit never installs a global `tracing` subscriber,** as `tracing`'s documentation asks of libraries. It does not turn on that
  crate's `log` feature, which adds work when nobody listens. Another crate in the same build can still turn it on.
- **Gauges are read when metrics are collected.** That lets a lag grow on a partition that delivers nothing. Each gauge is registered
  once for all the readers that share a meter or an implementation, because a gauge registered by each reader would outlive it:
  `opentelemetry` 0.33 offers no way to remove a callback.
- **Tests** never share an instance. In .NET, a reader takes an optional `IMeterFactory`, which comes with the runtime, and a test
  collects from its own factory. In Rust, a test hands the reader its own implementation of the interface. Log events and spans go to
  shared places: a Rust test carries its own subscriber through the reader's asynchronous work, and a .NET test tells its own events
  apart by a namespace name that no other test uses.

## Names

- **Metrics, and the labels of metrics and spans,** start with `spruit.` and are the same in both languages.
- **Log events, their fields and spans** have the names below, without a prefix, because their source already says that they are
  Spruit's. In .NET, `EventSource` names an event after its method and a field after its parameter, so `origin.switched` becomes
  `OriginSwitched` and `sequence_number` becomes `sequenceNumber`. No other name differs.

## Metrics

Every metric about a partition carries `spruit.namespace`, `spruit.hub` and `spruit.partition`. The other labels are:

| Label | Values |
| --- | --- |
| `spruit.origin` | `files`, `live`. For a check, the origin that was checked |
| `spruit.reason` | A reason that [Stream items](../../spec/stream-items.md) lists for mode changes (ITEM-12) or gap items (ITEM-18) |
| `spruit.outcome` | For a check, `passed`, `failed` or `abandoned`. Otherwise `ok`, `throttled`, `failed` or `cancelled`, the last when the consumer's cancellation interrupts the operation |
| `spruit.operation` | For storage, `list`, `read` or `properties`. For the hub, `open`, `reconnect` or `properties` |
| `spruit.attempt` | `first`, `retry` |
| `spruit.buffer` | The names of the bounded buffers, given when they are designed |

| Name | Type, unit | Other labels | Measures |
| --- | --- | --- | --- |
| `spruit.events` | counter, `{event}` | origin | Events yielded |
| `spruit.body.size` | counter, `By` | origin | Body bytes of those events |
| `spruit.origin.active` | gauge, 0 or 1 | origin | The origin being read. Both values are reported, and both are 0 while seeking |
| `spruit.switches` | counter, `{switch}` | reason | Mode changes yielded |
| `spruit.gaps` | counter, `{gap}` | reason | Gap items yielded by the partition's stream |
| `spruit.seam.checks` | counter, `{check}` | origin, outcome | Continuity checks made at a switch, a resume or a reconnect, each counted when it ends. A check that is still pending is not counted |
| `spruit.seam.duplicates` | counter, `{event}` | origin | Overlap copies dropped |
| `spruit.capture.first_event.delay` | histogram, `s` | none | Blob creation time minus the enqueued time of the blob's first event. Once for each blob with events that is read for delivery, if the reader has both times |
| `spruit.lag.time` | gauge, `s` | none | Time of collection minus the enqueued time of the last event yielded |
| `spruit.lag.sequence` | gauge, `1` | none | Distance in sequence numbers from the last event yielded to the newest in the hub's latest answer |
| `spruit.consumer.wait` | counter, `s` | none | Time for which output was ready and could not be handed over, because the consumer had not taken earlier output. Overlapping waits count once |
| `spruit.buffer.bytes.usage`, `spruit.buffer.bytes.limit` | gauges, `By` | buffer | How full each buffer bounded in bytes is, and its bound ([invariant 13](invariants.md)) |
| `spruit.buffer.events.usage`, `spruit.buffer.events.limit` | gauges, `{event}` | buffer | The same for each buffer bounded in events |
| `spruit.storage.requests` | counter, `{request}` | operation, attempt, outcome | Blob storage requests, each counted when it finishes |
| `spruit.storage.retry.wait` | counter, `s` | operation | Time spent in the waits of a retry strategy, Spruit's default or the program's own ([decision 0086](../decisions/0086-a-program-can-bring-its-own-retry-strategy.md)). A wait before a first try counts too, and so does one that is broken off, up to there, and the short wait after a strategy has said that a try may not go out ([decision 0090](../decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md)). Waits that run side by side add up. How a wait for a token is labelled is open |
| `spruit.hub.operations` | counter, `{operation}` | operation, attempt, outcome | AMQP receivers opened and reopened, and requests for partition properties, each counted when it finishes |
| `spruit.token.renewals` | counter, `{renewal}` | outcome | Tokens sent to renew the authorisation of an AMQP connection |
| `spruit.live.stalls` | counter, `{stall}` | none | Stalled live links noticed |
| `spruit.files.quiet` | counter, `{period}` | none | Times that a files-only read got no blob for the configured time and had learned of no later event from the hub ([decision 0053](../decisions/0053-which-source-a-read-uses.md), point 12) |

### What the numbers cannot say

- **`spruit.lag.time`** grows on a quiet partition too, and can jump because enqueued times can go backwards. Both lag gauges are left out
  until the reader has yielded an event.
- **`spruit.lag.sequence` is not a count of events,** because sequence numbers have holes
  ([decision 0028](../decisions/0028-what-sequence-numbers-may-be-used-for.md)). It is left out when the hub has given no answer, or when
  the reader has passed the last answer. The two numbers are subtracted as integers, and only the distance becomes an `f64`: converting
  them first could turn a distance of 1 into 0. Zero means only that the reader has reached the hub's last answer, which may be out of date, so
  it never proves that a reader has caught up.
- **`spruit.capture.first_event.delay`** takes one event from each blob, usually the one that waited longest. It leaves out the time to list
  and download the blob.
- **Two readers of one partition that share a meter or an implementation** have the same partition labels. Where all the labels of a
  metric are the same, counters are added together. A gauge reports only the value of the most recently started reader that has not
  ended, or nothing while that reader has no value. The documentation says so; a reader name is added only if someone needs it.
- **Shared work,** such as one AMQP connection or token for a whole namespace, is counted once, and its metrics and log events name
  only what it belongs to.
- **The libraries under Spruit may hide their own retries.** The storage libraries' own retries are off. The .NET library can still send a request a second time to sign in. Spruit counts that one too, with the `spruit.attempt` of the try that it belongs to ([decision 0072](../decisions/0072-the-storage-library.md)). For the AMQP libraries, this page will list what they hide.

### A gap that a merge holds back

A merged stream can hold a gap item back while another partition is idle ([MERGE-16](../../spec/merge.md)). The gap is counted and logged when
the partition's stream yields it, and not again when the merge releases it. An operator who collects these metrics or logs can
therefore learn of the gap while the consumer still waits for the gap item. If the merged stream ends with an error, the consumer gets the
waiting gap item first; if the consumer cancels, it does not ([decision 0032](../decisions/0032-how-a-merged-stream-ends.md)).

### Counts of decision 0019

These counts come from [decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md). `spruit.kind` is an AMQP type,
another kind that 0019 names, or `repeated-key`, for a value whose key a map held twice ([decision 0045](../decisions/0045-the-event-model.md)).

| Point | Name | Type, unit | Other labels | Counts |
| --- | --- | --- | --- | --- |
| 7 | `spruit.properties.converted` | counter, `{property}` | kind | Live values converted to Capture's form, by AMQP type |
| 7, 8 | `spruit.properties.dropped` | counter, `{property}` | origin, kind | Values dropped: live by AMQP type; in the files by one of the three kinds that point 7 names; from both as `repeated-key` |
| 5 | `spruit.properties.replaced` | counter, `{property}` | origin | Values that the reader replaced and delivered under point 5's rule for a timestamp before year 1, in annotations and in fields of the properties section. A live reader does not see a value that was changed before it arrived |
| 6 | `spruit.annotations.clashes` | counter, `{annotation}` | none | Live annotations left out because the properties section set the same field |
| 12 | `spruit.capture.mapping.changes` | counter, `{change}` | none | Confirmed changes in what Capture stores. What confirms one is open |
| 14 | `spruit.seam.differences` | counter, `{event}` | origin checked | Overlap events whose common views differ unexpectedly, after continuity held |
| 15 | `spruit.files.stalls` | counter, `{stall}` | none | Stalls of Capture noticed |

- **When the property counts are published is settled with the first implementation,** within rule 3: never a call for each event. Decision 0019 lets the reader decode properties late, after the batch was yielded or
  even after the reader has ended. Telemetry never forces an early decode.
- **Zero does not mean that nothing was changed.** The counts cover only properties that were decoded, and the wrapped `long` of point 8
  cannot be recognised in the files.
- **A stall is counted apart from switches,** because one noticed before the first event yields no mode change (ITEM-13).

## Log events

Each that concerns a partition has the fields `namespace`, `hub` and `partition` as well. A field whose value is not known is
left out. An `EventSource` event always has all its fields, so in .NET such a field carries a marker, which is chosen with the first
implementation, and the optional `ILogger` package leaves the field out.

| Event | Level | Other fields |
| --- | --- | --- |
| `reader.started` | information | `start`: `earliest`, `newest`, `time`, `sequence_number`, `offset` or `checkpoint`. A start at and one after a number or an offset have the same value |
| `reader.ended` | information | `outcome`: `cancelled` or `failed`; `error_kind` |
| `origin.switched` | information | `from`, `to`, `reason`, `reference` |
| `live.stalled` | warning | `reference`. Logged whether or not a mode change follows |
| `gap` | warning | `reason`, `last_known`, `next_found`, `requested` |
| `files.quiet` | warning | `reference`. A files-only read got no blob for the configured time, and knows of no later event in the hub. A quiet partition looks the same |
| `request.retried` | debug | `operation`, `error_kind`, `failed_tries`, `wait`. The last two are the number of failed tries before this one, and the wait before it in seconds. It is open when the entry is written, whether `wait` is the time that was asked for or the one that passed, what it says of a wait that is broken off, and which waits it includes after a strategy's "no" |
| `storage.unavailable` | warning | `error_kind`. Requests for the partition have been in trouble for 30 seconds ([decision 0085](../decisions/0085-how-long-spruit-waits-for-storage.md)). Logged once, until `storage.recovered` |
| `storage.recovered` | information | None. All its requests work again. Not logged if the read ends first |
| `metric.unsupported` | warning | `metric`. Rust only: the implementation does not know this metric's kind. Logged once for each metric, by the implementation or by the interface's own default |

`reference`, `requested`, `last_known` and `next_found` are sequence numbers. The first two have the meanings that [Stream items](../../spec/stream-items.md) gives them.
`last_known` and `next_found` are those of the bounds in ITEM-16. A gap item marks a possible
break in the stream, and either of its bounds can be unknown. A step in the numbers between two blobs has no event or counter of its own: the reader
logs and counts the gap item that it yields, with the reason of that item ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)).

These come from decision 0019:

| Event | Level | Other fields |
| --- | --- | --- |
| `files.stalled` | warning | `reference`. Logged whether or not a mode change follows |
| `values.dropped` | warning, capped | `kind`, `place`, `sequence_number`. Never the key. For the three types that stopped Capture where they were measured, the message says so (point 7) |
| `values.replaced` | warning, capped | `place`, `sequence_number`. Never the key. The reader replaced a value under point 5's rule for a timestamp before year 1. The original can also have been a string or a symbol |
| `annotation.clash` | warning, capped | `field`: which field of AMQP's properties section, from a closed list and not a key that the sender chose; `sequence_number` |
| `seam.difference` | warning | `sequence_number`; `differs`: the envelope fields or property kinds that differ |
| `capture.mapping.changed` | warning | `kind` |

The counts go on when a warning is capped. A capped warning says when it is the last one, so that silence afterwards is not mistaken for health. The size of the cap, and whether it
is per reader, are settled with the first implementation.

## Spans

`origin.open` and `seam.check`. Both are rare, and they show where the time goes at a switch. Each has the labels `spruit.namespace`,
`spruit.hub`, `spruit.partition`, `spruit.origin` and `spruit.outcome`. The outcome is `passed`, `failed` or
`abandoned` for `seam.check`, and `ok`, `throttled`, `failed` or `cancelled` for `origin.open`.

## Cost when nobody listens

The goal is that telemetry nobody listens to costs nothing measurable. What the platforms say:

- **.NET metrics:** recording typically takes less than 10 ns when nothing is collecting. It does not allocate with up to three labels
  given one by one, and Microsoft recommends `TagList` for more
  ([Creating metrics](https://learn.microsoft.com/dotnet/core/diagnostics/metrics-instrumentation)). Every metric about a partition has at
  least three labels, so the reader prepares its label values once and reuses them.
- **.NET spans:** `StartActivity` returns null when nobody is interested
  ([Tracing instrumentation](https://learn.microsoft.com/dotnet/core/diagnostics/distributed-tracing-instrumentation-walkthroughs)).
- **Rust `tracing`:** with the `log` feature off, a span or event is not built if no subscriber is interested ([`tracing`](https://docs.rs/tracing/latest/tracing/)).
- **Rust metrics:** a reader that was handed no implementation has nothing to call.

None of this covers preparing the arguments or setting up the metrics, so the cost is measured, in the harness that
[Performance](performance.md#measuring) plans:

- **Three cases of each benchmark:** (a) a build with telemetry compiled out; (b) the normal build with nobody listening, and in Rust no
  metrics implementation; (c) the normal build with everything collected.
- **Inputs held in memory,** so that network noise hides nothing: Capture files, a live stream whose properties need converting, and a stream
  that switches often. Each runs with large batches and with one event per batch.
- **Reported:** the crate features that the build turned on, events per second, allocations on every thread after warm-up, and, separately, the cost of creating a reader.
- **Pass mark for (b) against (a):** no added allocation after warm-up, and no difference in throughput beyond the spread between repeated
  runs of (a). (c) is reported without a pass mark.

## Hooks

Spruit adds no monitoring callbacks beyond those used by the interfaces above. A program that wants to act on how far behind it is can ask the read for the sequence number and the enqueued time of the newest event, as the reader last heard of them, and for when it heard them ([decision 0056](../decisions/0056-a-wait-limit-and-how-far-behind-a-read-is.md)).

## What other issues settle

- **When a stall of Capture is noticed,** and what happens when the hub does not answer:
  [#40](https://github.com/pcshrosbree/spruit/issues/40). For a stalled live link: [#30](https://github.com/pcshrosbree/spruit/issues/30).
- **Which failures end the stream, and the bounds of unresolved gaps:** [#27](https://github.com/pcshrosbree/spruit/issues/27).
- **Thresholds, the default values of the reader's set times ([decision 0067](../decisions/0067-the-readers-set-times.md)), and the names of settings:** [#28](https://github.com/pcshrosbree/spruit/issues/28).
