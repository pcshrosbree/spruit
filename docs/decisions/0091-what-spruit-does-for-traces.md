# 0091. What Spruit does for traces

> *Spruit links events to their senders itself: with a span for each batch that a program's loop gets, and one around the handler of a run. A program only has to listen. Each request to storage or the hub has a span too, and no single event has one. What Spruit does in the background does not fill the trace in which a read began. Where OpenTelemetry has names for such spans, Spruit uses them.*

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0030](0030-telemetry-interfaces-and-names.md) (point 7, that no span holds a property's value, with one exception, and which names are reported; and point 8, which spans there are)
- **Adds to:** [0030](0030-telemetry-interfaces-and-names.md) (point 2, what the optional Rust crate does), and [0019](0019-event-fidelity-across-capture-and-the-hub.md) (point 11, a second case in which properties are decoded before the program reads them)
- **Issue:** [#35](https://github.com/pcshrosbree/spruit/issues/35)

## Context

OpenTelemetry's [guide for libraries](https://github.com/open-telemetry/opentelemetry.io/blob/71b8637a64e56dee380bca7647bdf7aed07182e8/content/en/docs/concepts/instrumentation/libraries.md) expects a library to do the work for traces itself, so that a program that uses it writes no code for that. [Decision 0030](0030-telemetry-interfaces-and-names.md) gives spans through `ActivitySource` in .NET and `tracing` in Rust, and OpenTelemetry can collect both. But three things are missing:

- **From the sender to the reader.** The sender's trace context can stand in the event's own properties. If an event has neither property and an activity is current when it is prepared for sending, Azure's .NET client [writes that one's id](https://github.com/Azure/azure-sdk-for-net/blob/588fca9ffb8bda39cc5a595a60c325ef06caaddd/sdk/core/Azure.Core/src/Shared/MessagingClientDiagnostics.cs): as `Diagnostic-Id`, and with a further, experimental switch also as `traceparent`, the name that [W3C's Trace Context](https://www.w3.org/TR/trace-context/) uses. Azure's Rust client [does not write it](https://github.com/Azure/azure-sdk-for-rust/blob/6bcb3593354d1f5c285929a5c7e3bf31e7fa4d5c/sdk/eventhubs/azure_messaging_eventhubs/README.md).
- **Why a read waits.** The design has a span for opening an origin and one for a check at a switch, and none for an ordinary request to storage.
- **To which trace the work in the background belongs.** A read that begins inside a web request can go on for days after it, and its requests go on while the program does something else ([decision 0090](0090-corrections-to-how-spruit-waits-and-tries-again.md), point 9). In a trial in .NET, work that was started inside a request and went on after it landed in the trace of the ended request.

Nothing of this is built. All names in this record are placeholders, but for those of other projects.

## Decision

### From the sender to the program

1. **Spruit links events to their senders,** with two spans that OpenTelemetry's [conventions for messaging](https://github.com/open-telemetry/semantic-conventions/blob/v1.46.0/docs/messaging/messaging-spans.md) describe:
   - **"Receive",** for each batch that a program's own loop gets. It runs from the program's request until it has the batch. Its kind is *client*. A batch that Spruit has fetched ahead has none until the program gets it, and then only for the time in which the program waited.
   - **"Process",** around the handler for a batch, when a run calls one ([decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md)). It is the current span while the handler runs, so what the program logs or calls there belongs to it, also after it has waited for something. It ends when the handler returns, fails or is dropped, and before the progress is saved. Its kind is *consumer*.
   - **Each batch that is handed over has one of the two.** A program's own loop gets "receive", also inside a run. A run that calls a handler makes no "receive" for what it fetches itself, and a merge none for what goes into it.
2. **Each of them has a link to the sender of every event in the batch that carries a trace context, but a span has 128 links at most.** If it also has the link of point 11, that one comes first and counts. The others are for the first events of the batch that carry a context. If Spruit stops before it has looked at all events, a label on the span says so. A link for every event of a large batch would cost more with each. 128 is the limit that [OpenTelemetry's specification](https://github.com/open-telemetry/opentelemetry-specification/blob/v1.64.0/specification/trace/sdk.md#span-limits) gives as the default. A program that has set a higher one there still gets 128. The span also says how many events the batch has. A link has no labels.
3. **A link to a sender holds the ids of the sender's trace and span, and its flags.** That is the one exception to the rule that no property's value is reported (decision 0030, point 7). The sender chooses these values, and they have to have the right form. `tracestate` and everything else in the event stay out. So Spruit makes a new context from these three, marked as one from elsewhere, and does not pass on what a propagator gives it. The call of point 5 returns the same.
4. **If nobody listens to Spruit's spans, all this is to cost one check for each batch,** and no property is read for it. In both languages, a test counts the reads. If somebody listens, Spruit reads the properties of the events until the span has 128 links or the batch is at its end. So telemetry can then decode properties earlier than the program does, or that it never asks for. That changes no item of the stream, and a property that is converted or dropped is still counted once. In Rust, the reader hands the whole batch to the optional crate in one call, and reads nothing for it if the program has no such crate or the span is turned off. In .NET a listener can still decline a span after Spruit has read the properties for it.
5. **A program that wants a span of its own for one event can ask the event for the same context,** and link to it. If there is no valid one, it gets none. That is never an error, and gives no warning. In .NET it is a call on the event, and in Rust one of the optional crate.

   ```csharp
   if (e.TryGetTraceContext(out ActivityContext sender)) { … }
   ```

   ```rust
   if let Some(sender) = spruit_opentelemetry::trace_context(&event) { … }
   ```

6. **A propagator reads the context, and Spruit has no parser of its own.** The propagator decides which properties it reads, and a program can set another one. What it finds counts only if it gives a valid context. If it finds none, the program's own current span never takes the place of a sender.
   - **In .NET** it is the runtime's current `DistributedContextPropagator`, so no package is needed. The runtime also has to accept its id as an `ActivityContext`. OpenTelemetry's package has a setting of its own, which that propagator does not follow.
   - **In Rust** it is OpenTelemetry's global one, through the optional crate. If the program sets none, there are no links to senders.
   - **Spruit gives it the event's application properties as text.** Bytes that are text in UTF-8 count too: in our run, a header with a value that was sent through Kafka's endpoint [arrived as bytes](../../spikes/results/kafka-run.md#values-and-headers-sent-through-kafka). Other bytes are not given to it. Where the event has no `traceparent` at all, Spruit gives the value of `Diagnostic-Id` for it. It does not do that for a `traceparent` that is there but broken.
   - **The two languages can differ** in what their propagators accept, such as a later version of `traceparent`.

### Which spans there are

7. **One span for each request:** a page of a listing, a part of a file, a file's properties, or a question to the hub. It covers all tries of the request and all waits for them.
   - **It says how many tries went out, and how the request ended.** A second send to sign in belongs to the same try (decision 0072, point 5), and a wait after which nothing went out adds none. Some of the retries are noted in it, up to a fixed number. The count and the log entries cover all.
   - **It begins once there is room in memory for the answer,** and getting a token for the request comes after that and is part of it. The tries for the token are not counted in it. A request that ends while it still waits for room has no span.
   - **It ends once, when the work on the request ends,** and not when the program next asks for an item. In Rust that can be after the stream was dropped. If the limit ends the request, it has failed. If the program gives up only its wait for the next item, the request goes on, and so does the span. A run ends its requests as [decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md) says.
   - **It names no file,** and gives no text of storage or of a library.
8. **The two spans of decision 0030 stay:** opening an origin, and the check at a switch.
9. **There is no span for each event,** and none for a read from a local disk or from a stream of the program's own.

### Whose child a span is

10. **Spruit's spans begin traces of their own,** with two exceptions:
    - A request that is made for an opening or a check stands under that span, if there is one.
    - A "receive" span stands under the program's current span, if there is one, since the program made that call. In .NET that is the span that was current when the program asked. In a run it does not, and neither does "process": a run that begins inside a span would otherwise fill one trace for days.
11. **A span that begins a trace has a link to the span in which the read began,** if there was one that can be linked to. That is the program's current span when it asks for the first item: at the first `MoveNextAsync` in .NET, and at the first poll of the stream in Rust. For a run, it is the one in which the run starts. Spruit takes it once, and a later span of the program's does not take its place.
12. **In .NET, Spruit clears the current activity before it starts a span that begins a trace, and puts it back where the program goes on, also after a failure.** To give `StartActivity` an empty parent is not enough: it then takes the current activity, and that normally flows from the code that starts a task into the task. A wrong parent would break point 10 without a word.
13. **In Rust the link needs the optional crate.** In a trial with `tracing` and its OpenTelemetry layer, a link by the id of a span that had ended was lost without a word, and to keep the span open would delay its report until the read ends. So the crate keeps OpenTelemetry's own context from the start of the read. Without the crate, or without that layer in the program, Spruit's spans have no link at all. This link needs no propagator.

### Names

14. **"Receive", "process" and the questions to the hub have OpenTelemetry's names,** with the labels that its conventions for [Event Hubs](https://github.com/open-telemetry/semantic-conventions/blob/v1.46.0/docs/messaging/azure-messaging.md) give them, as far as decision 0030 allows their values: no id of a message, for example. A span's name is the operation and the hub, such as `receive orders`. Where a batch comes from several hubs, or the conventions leave the hub out for another reason, it is the operation alone. Where the events of a merged batch come from several partitions, the span names none of them. The conventions would put each on its link, and Spruit leaves it out to keep the links small. The documentation names the version. It is 1.46.0 at first. These names have the status Development, so they can change. Spruit then follows in a release that says so.
15. **All other spans and labels have Spruit's own names.** Beside them stand two of OpenTelemetry's general names, where they fit. They are stable and keep their form:
    - `server.address`, on a span about one remote host: that of the namespace, or of the storage account. So a request to storage reports the name of the storage account's host, which decision 0030 did not have.
    - `error.type`, only after a failure: Spruit's kind of failure, from its closed list.

## Consequences

- **In .NET, a program subscribes to Spruit's source and does nothing else.** In Rust it adds the optional crate, OpenTelemetry's layer for `tracing` and a propagator.
- **An operator can go from a batch to the senders of its events,** and with a run also from what the handler did.
- **In a large batch, links can be missing.** The label says that Spruit stopped looking, and not how many senders it missed. With a lower limit of the program's own, OpenTelemetry keeps fewer still.
- **Reading the properties costs time while somebody listens.** In one run of a small .NET program with 180 made-up events, a batch took about 6 µs without a context, and about 36 µs and 37 KB with 128 links. Spruit's own reader will be measured, in both languages.
- **In Rust, a sampler that decides when a span begins may not see the links,** since the optional crate adds them after `tracing` has made the span. That was not tried.
- **A program's own trace does not show Spruit's requests,** but for the time that "receive" took. The link stands on Spruit's span, and points to the program's. A short tool would be easier to read with one trace.
- **The trace in which a read began does not grow with Spruit's requests.** But a program with a loop outside a run that keeps one span current all the time gets a "receive" in that trace for every batch. Spruit's own traces can be kept or left out one by one, by the program's sampler. A request under an opening or a check shares that one's trace.
- **A read through many old files makes many spans,** if somebody listens. They come from the same source as the two rare ones, so a program that wants only those has to filter by name. The user guide is to show how, with the first telemetry.
- **Several requests can wait for the same new token.** Each span has its own wait in it, so together they can show more time than the token took.
- **An event whose sender wrote no context has none.** That includes events sent with Azure's Rust client, unless the program that sent them wrote it.
- **The optional Rust crate does more than decision 0030 gave it:** beside metrics, it reads an event's context and sets all links. It is bound to one version of `opentelemetry`, as before. That Rust uses `tracing`, and not OpenTelemetry's own interface, departs from the guide for libraries. The reason of decision 0030 still holds: that interface is at version 0.33, and [its project](https://github.com/open-telemetry/opentelemetry-rust/blob/853749f98f10224b37483959aba8f8e674545058/README.md) calls traces and propagators "Beta".
- **That Spruit's spans begin traces of their own departs from the guide's usual rule** too, by which a library uses the caller's span as the parent. The [specification](https://github.com/open-telemetry/opentelemetry-specification/blob/v1.64.0/specification/overview.md#links-between-spans) names a linked trace for long work that a short request began. That a link has no partition departs from the conventions for messaging, as point 14 says.
- **Tests:** a wrong parent changes no result, so nobody would notice it. A test starts a read inside a span, ends that, and looks at the trace and the link of what comes later. Others do the same for a request under a check, for a read that begins without a span, and for a cancellation in the middle of a request. More tests cover two handlers at the same time, an event without a context while the program has a span, and a `tracestate`, which must not come out.

**Not settled here:**

- **All names of Spruit's own.**
- **Whether Capture keeps `traceparent` and `Diagnostic-Id` in every case.** In our runs, short plain strings [came through unchanged](../../spikes/results/spike-a.md#what-capture-stores), but none of our events carried these two.
- **What clients in other languages write,** and how tools such as Azure Monitor show such links.
- **How a Rust program hands the optional crate's part to a read,** within what decision 0030 allows on the reader's path. When the crate comes stays as decision 0030, point 10, has it.
- **Whether Azure's libraries make spans of their own under Spruit's.** They can make one for each HTTP request, with an address that can show a file's path. Decision 0072 leaves open whether Spruit switches their logs and traces off.
- **Which span covers a reconnect to the hub.** That comes with the live reader.
- **A span for saving a checkpoint,** which OpenTelemetry's conventions for Event Hubs also describe. That belongs to the design of the run.
- **What "receive" shows if the program's request ends without a batch,** with a cancellation, an error, or another kind of item. In Rust a program can also drop its wait and ask again later, and it is open whether that is one "receive" or two.
- **How many retries one span notes, and what it says of them.** In Rust, OpenTelemetry's layer also puts log events on the span in which they come, so these count too.
- **How the tries for a token are reported,** as decision 0086 leaves open.
- **Which outcome a request has that was given up for another reason** than the limit or a cancellation.
- **Whether a check by choice that runs out of time counts as `failed` or `abandoned`,** as decision 0085 leaves open.
- **Whether a part that is fetched ahead gets a new span when it becomes needed.** That goes with its number, which decision 0090 leaves open.
- **The writer that puts the context into an event.** It comes later.

## Alternatives considered

- **To leave the links to the program,** with the call alone. Nothing would be read unless a program asks, and no property's value would be reported. But every program would write the same lines, which OpenTelemetry's guide wants to spare it.
- **Only the two spans, without the call.** A program with a loop of its own would have to read the context out of the properties itself to link its work to a single event.
- **A parser of Spruit's own, the same in both languages.** The languages would never differ. But a program's own propagator would not count.
- **All links, however large the batch.** The cost would grow with the batch, and by default the rest is lost later. OpenTelemetry's SDK for Rust keeps the first 128 links of a span, and its exporter for .NET sends the first 128.
- **A span for each try as well.** There would be more spans still, and Azure's libraries can make them.
- **No spans for requests.** A trace would not show why an ordinary read waits.
- **Every span under the one in which the read began.** It is easy to read for a short tool. In a program that runs on, one trace would grow without an end, and with the usual settings it would be kept or lost as a whole, by a choice made at the start.
- **To leave the parent to the platform.** The two languages would behave differently.
- **Spruit's own names everywhere.** They would not change with the conventions. But tools look for messaging by OpenTelemetry's names.
