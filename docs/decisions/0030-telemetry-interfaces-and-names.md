# 0030. Telemetry goes through each platform's own interfaces, and Rust metrics through a small one of Spruit's

> *Spruit reports what one partition's reader is doing as metrics, log events and spans, under names that both languages share. In .NET
> it uses the types that come with the runtime. In Rust it uses `tracing` for logs and spans, and for metrics a small interface that
> the core defines, which an optional package connects to `opentelemetry`. No telemetry ever holds a property key, a property value or
> an event body. [Telemetry](../design/telemetry.md) lists what is reported.*

- **Status:** Superseded in part by [0091](0091-what-spruit-does-for-traces.md)
- **Date:** 2026-12-21
- **Deciders:** Peter Shrosbree
- **Issue:** [#35](https://github.com/pcshrosbree/spruit/issues/35)

## Context

A consumer sees mode changes and gaps in the stream. An operator needs the same story outside it: which origin a partition is read
from, how far behind the reader is, and where it loses time.

- **.NET supplies all three interfaces with the runtime:** `Meter`, `ActivitySource` and `EventSource`. `ILogger`, which most
  applications read their logs through, comes from a separate package.
- **Rust's standard library supplies none.** `tracing` is the usual choice for logs and spans, and
  [decision 0027](0027-core-packages-take-only-needed-dependencies.md) already allows it as a small convenience. For metrics there is
  no equal. The `opentelemetry` crate is at version 0.x, where each new minor version may be incompatible: 0.32 came in May 2026 and 0.33 in
  September 2026 ([its versions](https://crates.io/crates/opentelemetry/versions)). If an application and a library use incompatible
  versions of it through its process-wide setting, the build succeeds and the library's metrics go nowhere, without an error.
- **Decision 0027** keeps a dependency out of a core package unless the package's function needs it, and puts optional support in a
  separate package.
- **OpenTelemetry's [conventions for messaging metrics](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-metrics/)** had
  the status Development, not Stable, on 21 December 2026. They define four metrics, and none for lag, an archive, a switch or a gap.

## Decision

1. **.NET logs use `EventSource`,** in the core packages. A small optional package passes the events on to `ILogger`. Metrics use
   `Meter`, and spans use `ActivitySource`. No core package takes a logging or OpenTelemetry package.
2. **Rust logs and spans use `tracing`. Rust metrics use an interface that `spruit-core` defines,** with no dependency. The application
   hands an implementation to the reader. An optional crate supplies one that passes metrics on to an `opentelemetry` meter. A reader
   that is handed none reports no metrics.
3. **The contract of the Rust interface:**
   - **Anyone may implement it:** Spruit's optional crate, an application that uses another metrics library, or a test.
   - **An implementation must be quick and must not fail.** The reader calls it on its own path, so it must not block, wait for I/O or
     panic. Its methods return nothing; it deals with its own errors. It can be called from several threads.
   - **What the reader passes.** For each metric: its name, kind, unit and description, and its labels. For a counter: the amount to
     add, never a running total. For a histogram: one observation at a time. For a gauge: a way to read its values (point 4).
   - **The reader calls it once for each metric it publishes,** when a batch is complete or when something rare happens, such as a
     switch. It never calls it for each event. These calls, and the ones in point 4, are the `dyn` calls that the design allows on the
     reader's path ([the Rust guide](../contributing/rust.md#hot-paths)).
   - **It can grow without breaking an implementation.** Its data types are marked `non_exhaustive`, and a method added later has a
     default body. An implementation that is handed a kind of metric it does not know ignores that metric and logs one warning that
     names it. That is the case when the core is newer than the optional crate. The default body of a later method does the same.
4. **A gauge is read when metrics are collected, and is registered once for all readers that share a meter or an implementation.** Its
   callback reports a value for each reader that has not ended, and leaves one out when there is no value to report. A reader leaves the
   callback when it ends, so its gauges stop. If several such readers have the same labels, only the one that started last is reported.
   Reading a gauge never blocks the reader.
5. **The metrics have Spruit's own names,** starting `spruit.`. The choice is looked at again when OpenTelemetry's messaging
   conventions are stable.
6. **Every metric about a partition carries the namespace, the hub and the partition.** No setting removes the partition.
7. **No metric, log event or span contains a property key, a property value or an event body,** nor a token or any other secret. A
   warning about a dropped property gives the partition, the event's sequence number, the kind of value and the place it was in. It
   never prints the key. The names of the namespace, hub and partition are reported.
8. **There are two spans at first:** opening an origin, and a seam check.
9. **Lag is reported as an age and as a distance in sequence numbers,** under the conditions of
   [decision 0028](0028-what-sequence-numbers-may-be-used-for.md), point 4.
10. **The Rust interface is not designed or published in advance.** This record settles that it exists and what it must do. Its types and
    signatures come with the first reader that records a metric, and the test that uses them. The same holds for both optional packages.

## Consequences

- The optional crate accepts the meter of one `opentelemetry` version. An application that passes it a meter of an incompatible version
  gets a build error, not missing metrics. Supporting a new version takes a new release of the optional crate, and none of the core.
- Spruit owns a public interface in `spruit-core` for good, and has to document and look after it.
- **#35 proposed to add no interface of Spruit's own.** This record departs from that for Rust metrics only, because Rust has no standard
  interface to use. .NET needs none.
- **An application has to add something to see everything.** Without the optional .NET package, Spruit's messages do not appear in
  `ILogger`. Without an implementation of the interface, Rust reports no metrics. The documentation says so where it introduces the
  reader.
- A newer core with an older optional crate can lose a metric of a new kind. The warning of point 3 is what shows it.
- **An application that takes its meter from `opentelemetry`'s process-wide provider must install that provider first.** A meter taken
  earlier does nothing for as long as it lives, and Spruit cannot detect that. A meter taken directly from the application's own
  provider avoids this.
- A hub with very many partitions makes many time series. An application can drop the partition label in its own metrics pipeline;
  counters still add up without it, and lag does not.
- Someone who investigates a dropped property has to find the event by its partition and sequence number, while it is still held,
  because the warning does not name the key.
- [Decision 0019](0019-event-fidelity-across-capture-and-the-hub.md) is still Proposed. The counts it asks for wait for it, and its
  point 7 has to say, before it is accepted, that the warning never prints the key.

## Alternatives considered

### Rust metrics as `tracing` fields

`tracing-opentelemetry` can turn specially named fields into metrics, and the core would take no new dependency. But a log filter on the
whole subscriber switches the metrics off without an error, and units are lost.

### `opentelemetry` in `spruit-eventhubs`, with the application handing over its meter

There is less to design. A version mismatch is a build error here too. But a 0.x type becomes part of the reader's public interface, so
moving to an incompatible `opentelemetry` version is a breaking release of Spruit's, and the crate could not sensibly be called stable
before `opentelemetry` is.

### `opentelemetry` in `spruit-eventhubs`, taken from the process-wide setting

Nothing is public. But a version mismatch, or a reader created before the application sets up its metrics, makes the metrics vanish without
an error. That is a poor property for monitoring.

### The `metrics` crate

It is widely used and independent of OpenTelemetry. It would be a dependency of the core for something that an optional package can supply,
and it is at 0.x too, with the same silent mismatch.

### `ILogger` in the .NET core packages

Most .NET users expect it. It would bring in `Microsoft.Extensions.Logging.Abstractions`, and the packages which that depends on, for every
user. Moving to it later is possible, but the `EventSource` events would have to stay for whoever listens to them.

### OpenTelemetry's names where the meaning is the same

Existing tools could use them. At most one of the four metrics matches one of Spruit's, and a dashboard built on a name breaks if the
convention changes it.

### Printing a dropped property's key, always or on request

It would be quicker to diagnose. The sender chooses the key, so it can hold something private, and logs are often kept and shared more widely
than the events.
