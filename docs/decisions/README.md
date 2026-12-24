# Decision records

Design decisions for Spruit, one per file. [Decision 0001](0001-record-decisions.md) explains
how decision records work. To add a record, copy [the template](0000-template.md) to a new
file. Name it with the next free four-digit number, a hyphen and a short title. For example, if
the last record is 0026, name the new one `0027-short-title.md`.

| No. | Decision | Status |
| --- | --- | --- |
| [0001](0001-record-decisions.md) | Record design decisions | Accepted |
| [0002](0002-single-repository.md) | One repository for both implementations | Accepted |
| [0003](0003-licensing.md) | Licensing: MIT for .NET, MIT OR Apache-2.0 for Rust | Accepted |
| [0004](0004-conventions.md) | Coding conventions, tooling and workflow | Superseded by 0020 |
| [0005](0005-dotnet-sdk-and-targets.md) | .NET SDK and target frameworks | Accepted |
| [0006](0006-rust-toolchain-and-msrv.md) | Rust toolchain and minimum supported version | Accepted |
| [0007](0007-connector-interface-stays-internal.md) | Keep the connector interface internal until a second connector exists | Accepted |
| [0008](0008-pull-based-primary-api.md) | Pull-based primary API: `IAsyncEnumerable` and `Stream` of stream items | Superseded in part by 0036 |
| [0009](0009-rust-output-is-columnar.md) | Rust output is columnar on Arrow, with no row structs | Superseded in part by 0036 |
| [0010](0010-amqp-transport.md) | AMQP transport: AMQP Lite and fe2o3-amqp behind narrow interfaces | Superseded in part by 0018 and 0059 |
| [0011](0011-rust-runtime-and-credentials.md) | Rust runtime and credentials: tokio and azure_identity | Superseded in part by 0059 |
| [0012](0012-hand-written-avro-decoder.md) | Hand-written Avro decoder with a generic fallback | Superseded in part by 0035 |
| [0013](0013-mixed-broker-groups-through-connectors.md) | Mixed-broker groups through per-broker connectors, never a multiplexing source | Accepted |
| [0014](0014-chained-sources-not-precluded.md) | Chained sources: neither built nor precluded | Accepted |
| [0015](0015-fsharp-package-priorities.md) | F# package priorities | Accepted |
| [0016](0016-groups-are-the-unit-of-assignment.md) | Groups are the unit of assignment; the fencing token is also the AMQP epoch | Accepted |
| [0017](0017-checkpoints-per-partition-committed-per-group.md) | Checkpoints are stored per partition and committed per group | Superseded in part by 0026 |
| [0018](0018-dotnet-amqp-transport-microsoft-azure-amqp.md) | .NET AMQP transport: Microsoft.Azure.Amqp behind a narrow interface; four checks must be cleared before a release contains the live reader; supersedes the .NET library choice of 0010 | Superseded in part by 0059 |
| [0019](0019-event-fidelity-across-capture-and-the-hub.md) | Event fidelity across Capture and the hub: one common view, an optional native view | Superseded in part by 0053 and 0057 |
| [0020](0020-conventions-signing-and-one-language-changes.md) | Coding conventions, tooling and workflow, with optional signing for contributors; supersedes 0004 | Accepted |
| [0021](0021-third-party-code-on-the-documentation-site.md) | Third-party code on the documentation site: notices, and no elk layout chunk; corrects one sentence of 0003 | Accepted |
| [0022](0022-brand-assets-authorship-and-use.md) | Brand assets: their licence (0003's MIT OR Apache-2.0) and using the name and logo | Superseded by 0024 |
| [0023](0023-naming-rules-for-the-public-interface.md) | Naming rules for the public interface: no brand name on a type, no bare `Stream`, no protocol word outside the connector | Accepted |
| [0024](0024-brand-assets-ownership-licence-and-use.md) | Brand assets: who owns them, their licence (0003's MIT OR Apache-2.0), and using the name and logo; supersedes 0022 | Accepted |
| [0025](0025-brand-assets-in-assets-following-codicil.md) | Brand assets: the `assets/` folder, laid out and checked as in codicil | Accepted |
| [0026](0026-merge-time-is-a-running-maximum.md) | The merge orders by a running maximum of the enqueued time, and a checkpoint keeps it; supersedes part of 0017 | Superseded in part by 0033 |
| [0027](0027-core-packages-take-only-needed-dependencies.md) | The core packages take only the dependencies their function needs, and small conveniences under its conditions; support for anything else goes in optional packages | Superseded in part by 0035 and 0036 |
| [0028](0028-what-sequence-numbers-may-be-used-for.md) | What sequence numbers may be used for: positions and order, never the size of a jump, except in a warning or telemetry that an invariant or accepted record allows; rewords invariant 3 | Accepted |
| [0029](0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md) | Positions are opaque but ordered, and both seam checks compare the sequence number, offset and enqueued time; rewords invariants 2 and 5 | Accepted |
| [0030](0030-telemetry-interfaces-and-names.md) | Telemetry: the runtime's own interfaces in .NET; `tracing` and a small metrics interface of Spruit's in Rust; Spruit's own names; never a property key | Accepted |
| [0031](0031-a-gap-item-waits-in-its-place.md) | In a merged stream a gap item waits in its place behind a held event of its own partition; changes invariant 7 | Superseded in part by 0033 |
| [0032](0032-how-a-merged-stream-ends.md) | How a merged stream ends: on an error it releases what it may, gives up the held events, yields the waiting gap items, then gives the error; on a cancellation, nothing more | Accepted |
| [0033](0033-a-group-that-carries-on.md) | A group that carries on passes over a quiet partition after a set time, and delivers its late events with a later release time; a failed partition ends the stream; changes invariants 7, 10 and 11, and supersedes parts of 0026 and 0031 | Accepted |
| [0034](0034-spike-b-does-not-decide-whether-to-build.md) | Spike B's result does not decide whether Spruit is built: its rule said stop, and the maintainer withdrew the rule after seeing the result; speed is something to measure and improve | Accepted |
| [0035](0035-an-unexpected-capture-schema-stops-the-read.md) | A Capture file with an unexpected schema is reported and stops the read; the core packages carry no general Avro library; supersedes part of 0012 | Superseded in part by 0037 |
| [0036](0036-who-owns-an-events-memory.md) | Who owns an event's memory: the batch in Rust, with events as views; the consumer in .NET, with pooled batches as an option; Arrow only in `spruit-arrow`; supersedes parts of 0008 and 0009 | Accepted |
| [0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md) | Which Capture files Spruit reads: two schemas, with harmless differences tolerated and reported; an internal boundary at which another decoder can take the place of Spruit's; supersedes part of 0035 | Superseded in part by 0042 |
| [0038](0038-strong-names-for-the-dotnet-assemblies.md) | Strong names for every .NET assembly from the first release, with one key pair kept in the repository | Accepted |
| [0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) | A Capture file in memory is read with a plain call, or as a stream of the same type of item as a partition's, which ends with the file and whose checkpoints cannot resume a partition; everything else is read asynchronously only; bounded channels inside the reader and none in the API | Accepted |
| [0040](0040-how-a-deflate-block-is-refused.md) | A `deflate` block is bounded by its decompressed size and not by how far it expands; a faulty or shortened stream is one error; for a stream that is also over a limit the two languages may name a different one | Accepted |
| [0041](0041-nothing-of-a-faulty-block-is-delivered.md) | A normal read delivers nothing of a block in which it finds a fault or that goes over a limit, and ends with an error after the blocks before it | Accepted |
| [0042](0042-schema-parts-that-do-not-affect-reading-are-not-checked.md) | Spruit does not check the parts of a Capture file's schema that do not affect how events are read, and reports that the text differs; supersedes part of 0037 | Accepted |
| [0043](0043-the-public-error-for-a-refused-capture-file.md) | A refused Capture file gives one public error, with its kind, the file's name and the place of the fault; a program cannot create it | Accepted |
| [0044](0044-copyleft-build-tools-for-dotnet.md) | A build tool for .NET may be under a copyleft licence if Spruit leaves it unchanged, never distributes it and keeps its reference private; the .NET packages stay permissive; adds to 0003 | Accepted |
| [0045](0045-the-event-model.md) | The event model: what 0019 left to it, the rules for events sent through Kafka's endpoint or over HTTPS, the core's event of a position, a time and a body, and a stream whose type names its event's type | Accepted |
| [0046](0046-our-own-copy-of-a-decompressor-for-rust.md) | The Rust crate has its own copy of miniz_oxide's decompressor, a small fork that stays fast on streams of many small blocks, and goes back to the original when a release of that does as well; adds to 0003 | Accepted |
| [0047](0047-static-analysis.md) | Static analysis: the build enforces what a tool can check exactly, a tool that is often wrong stays out, every list of forbidden calls has its proof, and the compiler's arithmetic checks stay off for .NET; with the tools that were left out, and why | Accepted |
| [0049](0049-errors-in-the-fsharp-package.md) | Errors in the F# package: a stream raises the C# exception, one helper runs a handler over a stream and returns a `Result`, and so does a call that gives a single answer; adds to 0015 | Accepted |
| [0050](0050-an-events-read-beside-the-combined-one.md) | A read of the events alone, beside the combined one, for a partition and for a group: the program must supply a function, which receives each gap in its place; no read of the other items alone | Accepted |
| [0051](0051-the-fsharp-helper-looks-inside-an-aggregateexception.md) | The F# helper looks inside an `AggregateException`: one with exactly one exception is replaced by it, until nothing changes, before the helper looks whether it knows the failure; adds to 0049 | Accepted |
| [0052](0052-the-consumer-group-of-a-live-read.md) | The consumer group of a live read: `$Default` and never exclusive without a coordinator; with one, the program has to name the group; adds to 0016 | Superseded in part by 0053 |
| [0053](0053-which-source-a-read-uses.md) | Which source a read uses: files first with an accepted lag (the default), live first with or without a limit, or files only | Superseded in part by 0064 |
| [0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md) | A chosen switch needs the position in both sources: otherwise the reader stays where it is, with no gap item; a reader that falls behind cannot switch by choice and skip older events that only the hub holds because Capture was switched on late | Superseded in part by 0053 and 0057 |
| [0055](0055-where-a-read-can-start.md) | Where a read can start: every start that Event Hubs has, and a checkpoint; the name says whether the given event is included; an offset that is not found ends the read with an error | Superseded in part by 0064 |
| [0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md) | A wait limit, and how far behind a read is: in .NET a program can get a time-out in place of an item, with nothing lost; in Rust a dropped wait loses nothing; a read tells the newest event that the reader last heard of | Accepted |
| [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) | Where a live read goes on after it has lost its place: it looks in both sources first; if neither holds the place, there is one gap item, and it goes on with the earliest later event that either source holds | Accepted |
| [0058](0058-a-run-and-how-it-saves-stops-and-fails.md) | A run, a helper over the pull interface that saves checkpoints: the four outcomes of a save; a failure ends the whole run, and an assignment with a new owner ends alone; at a stop, a loop that asks for the next item gets a normal end; the function for gaps is synchronous and can stop a read; adds to 0008 and 0050 | Superseded in part by 0066 |
| [0059](0059-a-hubs-settings-are-plain-data.md) | A hub's settings are plain data: the address of the Capture container, no client or credential, and no place for a secret; the credential is given where the hub is made, with an optional second one for storage; both are the platforms' own `TokenCredential`; hubs with different credentials share no connection; supersedes parts of 0010, 0011 and 0018 | Accepted |
| [0060](0060-the-testing-packages-and-their-reach.md) | The testing packages: one for each language, with a simulated service for the real reader; `InternalsVisibleTo` in .NET and a hidden module with the simulated service in Rust; a checked list of every internal part they use; no way to attach another source | Accepted |
| [0061](0061-the-stream-item-is-a-closed-type.md) | The stream item is a closed type: in C# a base class from which the four kinds derive, on .NET 11 also a union, so that the compiler can warn of a forgotten kind; in Rust an enum | Accepted |
| [0062](0062-another-event-under-the-same-number.md) | Another event under the same number: one gap item with the reason `position-mismatch`; the reader goes on in the source that holds the event it knows, and delivers nothing from the other until it finds its place there; if it cannot go on that way, the read ends with an error; adds to 0029, 0054 and 0057 | Accepted |
| [0064](0064-a-read-can-end-when-it-has-caught-up.md) | A read can end when it has caught up: for files only, the reader lists the files once, delivers what they hold and then ends normally; a partition that has ended normally stops holding its group back once its events have been released; adds to 0032, 0039, 0049, 0056, 0058 and 0066 | Accepted |
| [0066](0066-a-checkpoint-can-hold-a-start.md) | A checkpoint can hold a start: a partition that has given no event yet has an entry too, after a named event, at a named event, or a start to make again; a restart looks for the event that is named; a run can keep its progress for a group of several partitions and for a start at the newest event; adds to 0017, 0026, 0053 and 0055 | Accepted |
