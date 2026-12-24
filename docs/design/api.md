# A sketch of the public API

> *How a program would use Spruit, in .NET and in Rust side by side: open a partition or a group, say where to start, handle what comes back, set options and stop. The two
> have the same shape, each in its own idiom. A Capture file that a program holds in memory can be read as well, and with the same code. **No name on this page is final, except where a decision record settles it.***

> **Status:** a sketch for discussion, and no specification. Only the types of the error for a refused Capture file exist, and no public call gives it yet. The [decision records](../decisions/README.md) and the
> [specification](../../spec/README.md) win over it. The names follow the rules of [decision 0023](../decisions/0023-naming-rules-for-the-public-interface.md).

Spruit reads a partition's older events from the files that Event Hubs Capture writes to Azure Storage, *the archive*, and its recent ones *live* from the hub. A program sees one stream and
need not know which it is reading. The types for Event Hubs come from `Spruit.EventHubs` or `spruit-eventhubs`, and the rest from `Spruit.Core` or `spruit-core`
([Architecture](architecture.md#proposed-packages)).

## The shape

| A program wants to | .NET | Rust |
| --- | --- | --- |
| Read | `IAsyncEnumerable<StreamItem<EventHubsEvent>>` | `Stream<Item = Result<StreamItem<EventHubsEvent>, ReadError>>` |
| Tell the four kinds of item apart | A `switch` on the item's type | A `match` on an enum |
| Keep an event | Keep it: by default it owns its memory | Copy it, or keep its batch |
| Learn of an error | The loop throws | The stream yields one `Err`, then ends |
| Stop | Cancel the token, or leave the loop | Drop the stream |

The program asks for each item, and the reader works ahead only as far as its bounded buffers allow. So a slow program slows the reader, and needs to do nothing for it
([decision 0008](../decisions/0008-pull-based-primary-api.md), [invariant 13](invariants.md)).

**Reading is always asynchronous,** from the hub, from storage and from a file on disk, because each of them can make the program wait. (A call for files on disk is not designed yet: [#119](https://github.com/pcshrosbree/spruit/issues/119).)

**A read of a hub has no end of its own.** When it has caught up, it waits for new events. It goes on until the program stops it or it fails.

## Read one partition

The `settings` say which hub to read and where its Capture files are ([Options](#options)), and the `credential`, a `TokenCredential` of `Azure.Core` or `azure_core`, signs in to both. If storage needs another identity, the program gives a second one ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)). In .NET:

```csharp
await using var hub = new EventHub(settings, credential);
PartitionSource<EventHubsEvent> partition = hub.Partition("0");

await foreach (StreamItem<EventHubsEvent> item in partition.ReadAsync(StartPosition.Earliest, cancellationToken))
{
    switch (item)
    {
        case EventBatch<EventHubsEvent> batch:
            foreach (EventHubsEvent e in batch.Events)
            {
                await HandleAsync(e, cancellationToken);
            }

            break;
        case Watermark<EventHubsEvent> watermark:
            AdvanceTo(watermark.Time);
            break;
        case ModeChange<EventHubsEvent> change:
            Log($"now reading from {change.To}: {change.Reason}");
            break;
        case Gap<EventHubsEvent> gap:
            Report(gap);
            break;
    }
}
```

In Rust:

```rust
let hub = EventHub::new(settings, credential);
let partition = hub.partition("0");
let mut items = pin!(partition.read(StartPosition::Earliest));

while let Some(item) = items.try_next().await? {
    match item {
        StreamItem::Events(batch) => {
            for event in batch.events() {
                handle(&event).await?;
            }
        }
        StreamItem::Watermark(watermark) => advance_to(watermark.time),
        StreamItem::ModeChange(change) => log(change.to, change.reason),
        StreamItem::Gap(gap) => report(&gap),
    }
}
```

- **The stream's type names the event's type,** here `EventHubsEvent`, so the compiler knows every field of an event ([decision 0045](../decisions/0045-the-event-model.md)). The price in C# is that each kind of item names it too, and so do the partition and the group. In Rust, where the
  batch owns the data and an event is a view of it, the parameter says whose events they are; its exact form is open.
- **The Rust samples** run inside a tokio runtime, with `std::pin::pin`, `std::time::Duration`, `futures::Stream` and `futures::TryStreamExt` in scope.
- **Every program should look at gaps, and at their reason.** Every reason but one says that events may be missing. In a group, `source-stalled` says that a partition was passed over; its events can still come, and such a gap never has a `NextFound`. New reasons can be added, so
  a program has to cope with one that it does not know ([ITEM-16 and ITEM-18](../../spec/stream-items.md#gap-items)).
- **A gap has two sides:** `LastKnown`, the last event known before it, and `NextFound`, the first one found after it. Each gives a sequence number and, if known, an enqueued time. **Either side can be missing.** Without `LastKnown`, nothing earlier is
  known. Without `NextFound`, the reader had found nothing later in the origin that it checked, and no second gap follows when it does. (A `source-stalled` gap never has one: it reports a delay.) The specification calls the two
  *last known* and *next found*.
- **If events may be missing, nothing later in the stream clears the gap.** New events do not show that none was lost. The two times are clues only: enqueued times can go backwards, so a missing event can belong to a day outside them. So keep
  every daily report that the gap could affect marked as uncertain.
- **Mode changes and watermarks can be ignored.** A mode change also says which origin it leaves. A watermark promises that no event with an earlier merge time will come, or in a group no event with an earlier release time ([invariant 10](invariants.md)). No stream yields one yet:
  which signals allow it is open ([ITEM-8](../../spec/stream-items.md#watermarks)).
- **The compiler's help differs.** Rust refuses a `match` that forgets a kind of item. C# does not check such a `switch`. Its new union types are checked in a `switch` expression, but they
  need .NET 11, and Spruit also targets .NET 10 ([decision 0005](../decisions/0005-dotnet-sdk-and-targets.md)). The F# package offers a union of its own, which the compiler does check
  ([decision 0015](../decisions/0015-fsharp-package-priorities.md)).
- **Memory** follows [decision 0036](../decisions/0036-who-owns-an-events-memory.md). By default a .NET event can be kept or passed on. With pooled batches, its body is valid only until the batch is
  given back. A Rust event borrows from its batch; `event.to_owned()` gives a copy to keep.

## Read only the events

A program that wants only the events can leave the other kinds of item out. It must then supply a function, and that function receives each gap ([decision 0050](../decisions/0050-an-events-read-beside-the-combined-one.md)):

```csharp
await foreach (EventBatch<EventHubsEvent> batch in partition.ReadAsync(StartPosition.Earliest, cancellationToken).EventsAsync(ReportAsync))
{
    await HandleAllAsync(batch, cancellationToken);
}
```

```rust
let mut batches = pin!(partition.read(StartPosition::Earliest).events(|gap| report(&gap)));

while let Some(batch) = batches.try_next().await? {
    handle_all(&batch).await?;
}
```

- **The batches are those of the full stream,** in the same order, each with its checkpoint. The reader's errors are the same too, and so is a cancellation.
- **The function runs where the gap stands,** while the program asks for the next batch, and the read waits for it. That can be before the first batch, just before an error, or when no further batch comes. Deal with a gap before you save a later checkpoint: after a restart from there, it may not be reported again.
- **Mode changes and watermarks are left out.** A program that needs them reads the full stream.
- **A group is read in the same way.** Its gaps name the partition's source. One reason, `source-stalled`, says that a partition was passed over and that its events can still come.
- **Filtering the full stream for batches is not the same:** that drops the gaps without a word.
- **How the function stops the read is open.** In .NET it can throw: the exception comes out of the loop, and an error of the reader that would have come next is not seen. A program that has to stop at a gap can always read the full stream.
- **The function's form is a sketch.** In C#, `ReportAsync` returns a `ValueTask`, which the read awaits. In Rust, `report` is an ordinary function, and the read goes on when it returns.

## What an event holds

An event has its sequence number, enqueued time, partition key, properties and body, and its *origin*, archive or live. [The event model](../../spec/event-model.md) has all its fields. A program sees them in a *common view*. The common view is the same from the archive and live, as far as decisions [0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) and
[0045](../decisions/0045-the-event-model.md) cover a value, apart from the origin itself and the unsigned number below. For bodies, that is plain data and a string sent as an AMQP value. The
price is that a live event, too, is shown with the types that Capture keeps:

- **Some application properties change their type.** A boolean or a small integer becomes a 64-bit integer, a `float` a `double`, and a UUID or an ordinary timestamp text.
- **Some are left out,** among them `decimal128`, lists, maps and timestamps outside the years 1 to 9999. The event's properties then say that something was dropped.
- **One wrong value cannot be noticed.** An unsigned 64-bit property above the signed maximum is dropped live, and comes from the archive as a negative number, without a sign that it is wrong.
- **Three types can stop Capture.** In our trials, one value of each stopped it for the partition, both as an application property and as the message body (an AMQP value section): a `decimal32`, a `decimal64`, and an AMQP `char` above U+FFFF. Avoid
  them in both places when Capture is on ([Known limitations](known-limitations.md)).
- **The native view keeps what the hub delivered,** which can still differ from what was sent. It is an option, for live events only.
- **The body can be missing,** which is not the same as an empty one.
- **Within a partition, sequence numbers rise, with holes.** Never expect `last + 1`, never count events by subtracting, and never compare numbers of two partitions ([invariant 3](invariants.md)).

It also has more than one time:

| Time | What it is | What it is for |
| --- | --- | --- |
| Enqueued time | When the hub took the event. It can go backwards within a partition, though we saw no such step in our trials | Reporting when an event reached the hub |
| Merge time | The running maximum of the enqueued times of events admitted to this partition's stream. It never goes backwards. [Decision 0026](../decisions/0026-merge-time-is-a-running-maximum.md) says where the maximum starts on resume | A partition's watermarks, and the order of a group that waits |
| Release time | In a group: the merge time, or a later one after the group has passed over the partition ([decision 0033](../decisions/0033-a-group-that-carries-on.md)) | A group's order and watermarks |

So no watermark says that a day by *enqueued* time is complete. In a group that carries on, none says it of a day by *merge* time either.

## Say where to start

For a read of [files only](#which-source-a-read-uses), every row looks at the archive alone, whatever the hub holds. On a resume it waits while the archive has not reached the checkpoint. If the archive has passed it without holding it, a gap item comes first, unless one already covers that break.

| Start | Meaning |
| --- | --- |
| Earliest | The oldest event that the archive or the hub holds |
| Newest | The first event after the end that the hub reports for this start. With files only, the first after the end of the files |
| At a time | The first event enqueued at that time or later, in whole milliseconds. For later than T, ask for the first whole millisecond after T. A time before everything still held starts at the oldest event; a time that lies ahead waits |
| At a sequence number N | The first event numbered N or greater. If N is older than anything still held, a gap item comes first |
| After a sequence number N | The first event numbered greater than N. A start after the highest possible number is refused |
| At an offset, or after one | The event with that offset, or the one after it. If the reader does not find it, the read ends with an error. The reader looks in the hub first, so it opens a receiver for the search, unless it reads files only. On files it can be slow, since the reader has to look through them |
| From a checkpoint | The event after the saved one, which the reader first looks for again. If neither the archive nor the hub can show that nothing was lost since, a gap item comes first |

In code: `StartPosition.Earliest`, `Newest`, `At(time)`, `AtSequenceNumber(n)`, `AfterSequenceNumber(n)`, `AtOffset(text)` and `AfterOffset(text)`. The name says whether the given event is included, so there is no flag.

Sequence numbers and offsets are Event Hubs' own terms, so the Event Hubs package offers those starts. They are for one partition only, since they mean something else in each.

The program always says it. There is no default, because a wrong guess either reads years of events or silently leaves them out.
[Decision 0055](../decisions/0055-where-a-read-can-start.md) and [ITEM-19](../../spec/stream-items.md#starts-and-resumes) have the rules.

## Read a group

A group merges the streams of several partitions, also of different hubs, into one ([Partition groups and merge](groups-and-merge.md)). It is read as a partition is. Here `europe` and `asia` are two hubs, opened as above:

```csharp
var group = new PartitionGroup<EventHubsEvent>(
    "all-sites",
    [europe.Partition("0"), europe.Partition("1"), asia.Partition("0")],
    StallPolicy.CarryOnAfter(TimeSpan.FromMinutes(5)));

await foreach (StreamItem<EventHubsEvent> item in group.ReadAsync(StartPosition.At(since), cancellationToken))
{
    Handle(item);
}
```

```rust
let group = PartitionGroup::new(
    "all-sites",
    [europe.partition("0"), europe.partition("1"), asia.partition("0")],
    StallPolicy::CarryOnAfter(Duration::from_secs(300)),
);
let mut items = pin!(group.read(StartPosition::At(since)));

while let Some(item) = items.try_next().await? {
    handle_item(item);
}
```

- **The stall policy has to be given,** because either choice costs something ([Stall policy](groups-and-merge.md#stall-policy)):
  - *Wait* gives the events in the same order on every replay from the same checkpoints over the same events. But one quiet partition can hold up the group without limit.
  - *Carry on* acts when the merge has held events for the set time without being able to release one. Time in which the program asks for nothing does not count. It then passes over the partitions that hold
    it up, and says so with a gap item for each. Their events can come later, with a later *release time* that keeps this run in order, and a replay can give another order.
- **When a quiet partition comes back,** its next event makes it count again, and no item says so. A long backlog can then hold up the others. If it holds the group up again for the set time, another gap follows.
- **A gap keeps its place among its own partition's events,** and that says nothing about time: another partition's event can come before it, although its enqueued time lies between the gap's two. Under *wait*, a gap behind an event that is held back waits with it
  ([MERGE-16](../../spec/merge.md#items-of-the-merged-stream)).
- **A partition that fails ends the group's stream,** under both policies ([When a read fails](#when-a-read-fails)).
- **The start applies to each partition:** the earliest event, the newest, a time, or each partition's own checkpoint. A start at a sequence number or an offset is for a single partition. Each event, gap and mode change carries the id of its partition's source, which is different for partition 0 of two hubs. What the id looks like is open
  ([#34](https://github.com/pcshrosbree/spruit/issues/34)). One batch can hold events of several partitions.
- **A `PartitionSource` can be read, or passed to a group, and no more.** What it does inside is the connector interface, which stays internal
  ([decision 0007](../decisions/0007-connector-interface-stays-internal.md)).
- **A partition group is not an Event Hubs consumer group.** The first names the partitions to merge. The second belongs to the hub, which limits how many can read one partition live in it at once
  ([The consumer group](#the-consumer-group)). Reading files takes no such place.

## When nothing comes

A program can take control back when no item has come for a while, for example to write out what it has gathered or to save its checkpoint, and then go on with the same read. Nothing is lost or repeated by that ([decision 0056](../decisions/0056-a-wait-limit-and-how-far-behind-a-read-is.md)).

In .NET, the read takes a limit. The names here are placeholders:

```csharp
await foreach (var next in partition.ReadAsync(start, cancellationToken).WithWaitLimit(TimeSpan.FromSeconds(30)))
{
    if (next.IsTimeOut)
    {
        await FlushAsync(cancellationToken);
    }
    else
    {
        Handle(next.Item);
    }
}
```

In Rust, it is the usual `timeout` of tokio around the next item:

```rust
loop {
    match tokio::time::timeout(Duration::from_secs(30), items.try_next()).await {
        Err(_) => flush().await?,
        Ok(item) => match item? {
            Some(item) => handle_item(item),
            None => break,
        },
    }
}
```

- **A time-out says only that no item came.** The partition may be quiet, but the reader may also be opening a file or connecting again. It does not mean that the reader has caught up.
- **In .NET, do not write this by hand** with `WaitAsync` around `MoveNextAsync`. Asking again while the first request is pending can lose events, repeat them, or end the process.
- **It never takes the place of an error that is due.** Items that come before the error still come first.
- **It works for a partition, a group and a read of the events alone.** The function for gaps does not run while the program handles a time-out.
- **A program can also ask the read how far the partition goes,** as the reader last heard: the sequence number and the enqueued time of its newest event, and when the reader heard them. The answer comes at once, sends no request, and can be old or empty.

## Stop

- **.NET.** Cancelling the token ends a read that is waiting: the loop throws `OperationCanceledException`, as .NET programs expect. A handler that is running has to watch the token itself. Leaving the loop, with
  `break` or by an exception of the handler, stops the read too, and waits until what it alone used is released. The read obeys the token of the call and also one that the loop brings, as `WithCancellation` and
  `Parallel.ForEachAsync` do.
- **Rust.** Dropping the stream stops the read. `pin!` keeps the stream alive to the end of the enclosing block, so put the loop in a block that ends where reading should stop. A drop cannot wait: the
  clean-up goes on in the background, and needs a runtime that is still running. Whether a `close` that waits is needed is open.
- **Live reads share an AMQP connection per namespace** ([decision 0010](../decisions/0010-amqp-transport.md)), if their hubs were given the same credential for the hub ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)). Ending one read leaves the connection available to the others. How hub objects share it and when it closes
  are open.

## When a read fails

**An error is not a gap.** After an error nothing more comes; after a gap the stream can go on. Which failures end a stream, and what the other kinds of error are, is open
([#27](https://github.com/pcshrosbree/spruit/issues/27)).

If the program keeps reading and does not cancel, it gets one error, last. Before a group reports a source's error, it releases the events that it still may, each with the mode changes and gaps that follow it, and then yields
the ones left over. So a gap's `LastKnown` can be an event that the program never received. Cancelling ends the group at once, even if an error is waiting ([MERGE-17](../../spec/merge.md#items-of-the-merged-stream)).

| How the program reads | What it gets when a read fails and nothing was cancelled |
| --- | --- |
| .NET, `await foreach` | The reader's exception, from the wait for the next item |
| .NET, through Rx (`Spruit.Reactive`) | `OnError`, with the reader's exception |
| .NET, `await Parallel.ForEachAsync` ([below](#several-workers)) | The reader's exception. If a handler failed as well, `await` gives one of them, and the task's `Exception` can hold both |
| Rust | An `Err` with the stream's error type, called `ReadError` here, and then the end of the stream |

A .NET program can also meet the exception inside another one. On a task that has failed, `Wait()` throws an `AggregateException` and `Exception` holds one. On a channel whose writer completed it with an error, `ReadAsync`
first returns the items that are still queued, and then throws a `ChannelClosedException` with the error inside.

**A program has to be able to name every type that reaches it.** So no exception whose type is internal to a package may come out of it: a program could catch that only by a base type, in the worst case `Exception`. Where a
standard .NET type says what went wrong, such as `IOException`, Spruit uses it. In Rust the stream's error type is part of its signature.

**Open:**

- **Which other types there are, and exactly what they carry.** One is settled: the error for a refused Capture file says what is wrong, which file if known, and where the fault is if it has a position
  ([decision 0043](../decisions/0043-the-public-error-for-a-refused-capture-file.md)). No error holds an event's contents or a secret, even in an error it wraps
  ([CAP-33](../../spec/capture-file.md#errors) says so for this one).
- **How a program tells a failure of the reader from one of its own.** A type that both can throw, such as `IOException`, does not say which failed.

To settle before the reader first throws one to a program.

## Remember the place

Each batch gives the checkpoint that stands after its last event. The program saves it when it has *handled* that batch and everything before it, not when it has received them. After a restart
it can get events again that it handled after its last checkpoint ([invariant 14](invariants.md)).

```csharp
await HandleAllAsync(batch, cancellationToken);
await SaveAsync(batch.Checkpoint, cancellationToken);
```

```rust
handle_all(&batch).await?;
save(batch.checkpoint()).await?;
```

- **A checkpoint is more than a number:** it holds what the reader needs to find the event again and to keep the merge's order ([Coordination and checkpoints](coordination.md#checkpoints)). A program stores it whole. The samples here save a partition's; a file's
  [cannot resume one](#read-a-file-that-is-in-memory).
- **A group's checkpoint** has a part for each partition, saved together. A partition that has given nothing since the last checkpoint keeps the part it had. One for which no position was ever saved has none, and
  where it starts after a restart is open ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **In which form a program without a coordinator stores a checkpoint,** and how it hands it back at the start, is open. Where several instances share the work, the
  [coordinator](coordination.md) keeps the checkpoints. Its API comes with stage 4 of the [roadmap](../../ROADMAP.md) and is not sketched here.

## Options

The namespace, the hub and the archive have to be given. Beyond those, a program names only what it changes. Several of the default values are still to be chosen.

```csharp
var settings = new EventHubSettings(
    "example.servicebus.windows.net",
    "orders",
    Archive.Capture(new Uri("https://example.blob.core.windows.net/orders-capture")))
{
    ConsumerGroup = "order-reports",
    ReadFrom = ReadFrom.FilesFirst(acceptedLag: TimeSpan.FromMinutes(10)),
    IncludeOffset = true,
};
```

```rust
let settings = EventHubSettings::new(
    "example.servicebus.windows.net",
    "orders",
    Archive::capture("https://example.blob.core.windows.net/orders-capture")?,
)?
    .consumer_group("order-reports")?
    .read_from(ReadFrom::FilesFirst { accepted_lag: Duration::from_secs(600) })
    .include_offset(true);
```

| Option | What it sets | From |
| --- | --- | --- |
| Consumer group: `ConsumerGroup`, `consumer_group` | Which of the hub's consumer groups a live read joins. Without a coordinator the default is `$Default`; with one, the program has to name the group, unless it reads files only ([below](#the-consumer-group)) | [Decision 0052](../decisions/0052-the-consumer-group-of-a-live-read.md) |
| Source: `ReadFrom`, `read_from` | Files first with an accepted lag, live first with or without a limit, or files only ([below](#which-source-a-read-uses)) | [Decision 0053](../decisions/0053-which-source-a-read-uses.md) |
| Return to the archive | For files first only. By how much time a live read may fall behind the partition's newest event before the reader checks whether it can go back to files | [Switching policy](reader.md#switching-policy) |
| Time before a silent live link is checked | When the reader looks in the archive for events that the link did not bring | [Switching policy](reader.md#switching-policy) |
| A file in storage's archive tier | It cannot be read before it is restored. A gap item says so, and this option says whether the reader then goes on or ends with an error. This is no option for a damaged file or an unexpected schema, which have rules of their own ([decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)) | [Archive mode](reader.md#archive-mode) |
| Include the offset | Off by default. The reader keeps it for its own checks in any case | [Decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) |
| Native view | A live event as AMQP delivered it, beside the common view. Off by default, and built later | [Decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) |
| Decoder limits | How large a file's parts may be, also for [a file in memory](#read-a-file-that-is-in-memory) | [Decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md) |
| Read-ahead memory | How much may be held for a program that is slow, or for a merge | [Invariant 13](invariants.md) |
| Pooled batches, .NET only | Batches in memory that is used again. Rust needs no such option: its batches already own their memory, and events are views of it | [Decision 0036](../decisions/0036-who-owns-an-events-memory.md) |

The settings are plain data, with no place for a secret, and each value is checked when it is set. The archive is the address of its container, and the format of the blob names if that is not Capture's default ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)).

The two languages differ in form: properties in .NET, methods in Rust. Both let Spruit add an option later without breaking a program.

### Which source a read uses

| Choice | .NET | Rust |
| --- | --- | --- |
| Files first | `ReadFrom.FilesFirst(acceptedLag)` | `ReadFrom::FilesFirst { accepted_lag }` |
| Live first | `ReadFrom.LiveFirst(within)` or `ReadFrom.LiveFirst()` | `ReadFrom::LiveFirst { within }`, an `Option` |
| Files only | `ReadFrom.FilesOnly(askHub)` | `ReadFrom::FilesOnly { ask_hub }` |

[Decision 0053](../decisions/0053-which-source-a-read-uses.md) has the rules:

- **Files first** is the default. The reader takes files wherever they hold what the program asked for. When they run out, it waits for the next one if that keeps it within the accepted lag, and otherwise tries to go live. It also goes live if Capture has stalled, whatever the lag. The lag is a target and not a bound.
- **Live first** is for a program that wants the hub's own history rather than the files. The reader tries to go live at once. With `within`, it reads files until it is within that time of the partition's newest event, or until they run out. If only the hub holds the event or the checkpoint to start at, it begins live in any case. If a check by choice finds that the hub does not hold its position, it goes on with the files and tries again later. If it loses its place while it is live, [decision 0057](../decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) says where it goes on. While it is live, it holds a receiver and takes its share of the hub's egress. If Capture has stalled, it goes live in any case.
- **Files only** never opens a receiver, so it needs no [consumer group](#the-consumer-group). It waits for new files for as long as the program lets it, and misses what never reaches a file. *Earliest* is the first event in the files, even if the hub holds older ones. With `askHub` on, a later event in the hub can show that Capture has stalled, and a gap item says so. Without that, missing events can go unnoticed.
- **Both times are measured against the partition's newest event,** not against the clock.
- **To change the choice,** stop, and start again from the last checkpoint. It cannot be changed during a read.

### The consumer group

A consumer group belongs to the hub. A receiver on the hub is always in one, and in each group the hub limits how many can read a partition at once ([Platform facts](platform-facts.md#verified-facts)). [Decision 0052](../decisions/0052-the-consumer-group-of-a-live-read.md) has the rules:

- **Only a live read uses it,** and a start at an offset, which the reader first looks for in the hub. Reading files does not.
- **A program without a coordinator can leave it out,** as every example on this page could, the one that merges partitions too. It then reads in `$Default`, which every hub has. Its reader is never exclusive, so it disconnects nobody.
- **`$Default` is shared.** In one group, a partition has room for five such readers. An exclusive reader there, such as Microsoft's Event Processor, keeps them all out. That may show only when the read goes live, long after the program started. So give a program that keeps running a group of its own.
- **Two copies of such a program do not share the work.** Each reads the events for itself. To divide partitions among instances, use a [coordinator](coordination.md).
- **A program with a coordinator has to name the group,** for each hub that it does not read as files only, or Spruit refuses to start. Its reader is exclusive: it can disconnect other readers of its partitions in that group. The program may name `$Default`, if that is what it wants. All its instances use the same group.
- **Spruit creates no consumer group.** The one that a program names has to exist.

**Which reads never need one?** A read of [files only](#which-source-a-read-uses), also with a coordinator, and the read of [a file in memory](#read-a-file-that-is-in-memory). A program that reads files first and accepts a long lag normally reads files alone, but if Capture stalls, the reader goes live.

## Read a file that is in memory

A test, a tool, or a function that a storage event starts can hold a whole Capture file as bytes. The Event Hubs package has two ways to read it ([decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)).

**With the handler for a partition.** The asynchronous read gives the same type of item, so one handler serves both. A program opens one source or the other:

```csharp
async Task HandleItemsAsync(IAsyncEnumerable<StreamItem<EventHubsEvent>> items)
{
    await foreach (StreamItem<EventHubsEvent> item in items)
    {
        Handle(item);
    }
}

if (fromFile)
{
    await HandleItemsAsync(CaptureFile.ReadAsync(bytes, cancellationToken));
}
else
{
    await HandleItemsAsync(partition.ReadAsync(StartPosition.Earliest, cancellationToken));
}
```

```rust
async fn handle_items(items: impl Stream<Item = Result<StreamItem<EventHubsEvent>, ReadError>>) -> Result<(), ReadError> {
    let mut items = pin!(items);
    while let Some(item) = items.try_next().await? {
        handle_item(item);
    }
    Ok(())
}

if from_file {
    handle_items(CaptureFile::read(&bytes)).await?;
} else {
    handle_items(partition.read(StartPosition::Earliest)).await?;
}
```

What the file's stream promises is less than a partition's:

- **It ends when the file does,** without an error, and the program goes on after the loop. A partition's stream never does that.
- **A read that succeeds gives event batches only.** That there is no gap says nothing about what is missing: one file cannot show whether there are events before it or after it.
- **Its checkpoints cannot resume a partition.** A checkpoint says what kind of read it came from, also when it is stored, and a partition's read refuses a file's with an error. Accepted, it could pass over events in silence. So a handler that saves
  checkpoints needs another place for a file's, or leaves the saving out: one saved over a partition's can cost the last place to resume from.
- **Its merge times** count from the file's first event, so they can be earlier than a partition's for the same events.
- **It takes one whole file.** Several files, other starts and groups wait for [#112](https://github.com/pcshrosbree/spruit/issues/112).

**With a plain call,** for code that only wants the events:

```csharp
foreach (EventHubsEvent e in CaptureFile.ReadEvents(bytes))
{
    Handle(e);
}
```

```rust
for block in CaptureFile::open(&bytes)?.blocks() {
    let block = block?;
    for event in block.events() {
        handle_event(&event);
    }
}
```

- **Rust gives the file's blocks and .NET its events,** for the reason that holds for batches: a .NET event owns its memory, and a Rust event is a view into the block that does.

**For both ways:**

- **They take options too,** not shown here: the decoder's limits, and whether an event has its offset.
- **They give the reader's events,** with the same values and the same checks. A fault ends the read with an error, after the events of every block before it. Whether the asynchronous read gives a gap item before that error is open
  ([#27](https://github.com/pcshrosbree/spruit/issues/27)), so a handler should not assume that a file never gives one. One fault they cannot see: a file that was cut off exactly between two
  blocks looks whole, unless the program knows how long it should be.
- **Decoding keeps the thread busy,** in the asynchronous read too: nothing in it waits. Neither way stops in the middle of a block. The asynchronous read in .NET looks at a cancellation before each batch, and in Rust the program can drop the stream.
  In Rust the stream need not give way to other tasks between batches. For a large file, open it and go through its blocks inside tokio's `spawn_blocking`.
- **The boundary for another decoder stays internal** ([decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).

**There is no plain call that reads from a hub, storage or disk.** It would have to block a thread while it waits. A program that can afford that has the means already: `ToBlockingEnumerable()` in .NET, or a tokio runtime's
`block_on` in Rust. Neither belongs inside asynchronous code, where blocking can hang or panic.

## Several workers

**Inside, the reader joins its stages with bounded channels** ([decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)): those that fetch, decode and deliver. In .NET that is `System.Threading.Channels`, part of the runtime, and in Rust `tokio::sync::mpsc`. In both,
a writer that awaits its write waits while the channel is full. .NET's channel does so in its default mode; its other modes drop items, which invariant 13 forbids.

**A channel's capacity is not enough by itself.** It counts items and not bytes, and one batch can be far larger than another. The memory that a group reads ahead has one budget in
bytes, which counts all the memory of every batch it keeps, and every copy. And while the program is asking for an item, there must be room for the next item of each partition that holds the merge up or has been passed over. Otherwise
a full buffer elsewhere could stop the group for good ([MERGE-20](../../spec/merge.md#stall-policy)).

**The API has no channel,** in either language. It would be a second way to read, whose cancellation, queued items and failures Spruit would have to specify. A program that needs a queue puts its own channel behind the loop, and
then also has to stop what fills it: in .NET, abandoning a `ChannelReader` does not tell the producer. The most common reason for a queue, several workers, needs none:

```csharp
await Parallel.ForEachAsync(
    partition.ReadAsync(start, cancellationToken),
    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
    async (item, stop) => await HandleInAnyOrderAsync(item, stop));
```

```rust
partition
    .read(start)
    .try_for_each_concurrent(8, |item| async move { handle_in_any_order(item).await })
    .await?;
```

The Rust one runs up to eight handlers at a time inside one task: they take turns, and do not run on several threads.

**Both are only for work that may finish in any order.** A gap can then be handled before the batch in front of it is done. After an error, .NET asks the running handlers to stop and waits for them,
and Rust drops them where they are. In Rust the handler's error has to be the stream's error type, or be mapped to it. A program that needs the order keeps the plain loop.

**Whenever a program hands items on,** to workers or to a queue:

- **Handing an item on is not handling it.** Save a checkpoint only when the work at the far end is done, for that batch and everything before it.
- **Limit how many batches may be done ahead of the saved checkpoint.** One slow batch holds the checkpoint back while the other workers go on. After a crash, all that work may have to be done again.
- **With pooled batches,** the duty to give a batch back passes to whoever accepts it. Each batch is given back exactly once, also one that was refused, or accepted and never handled. The examples use the default form,
  which has no such duty.

A sample that feeds TPL Dataflow may come later.

## If you know Microsoft's clients

What the options of Microsoft's own clients for reading become here, as of `Azure.Messaging.EventHubs` 5.12.2 for .NET and `azure_messaging_eventhubs` 0.17.1 for Rust:

| .NET: `ReadEventOptions` and `EventPosition` | Rust: `OpenReceiverOptions` | In Spruit |
| --- | --- | --- |
| `MaximumWaitTime` | `receive_timeout` | [A wait limit](#when-nothing-comes) in .NET, and `timeout` in Rust. Neither ends the read |
| `TrackLastEnqueuedEventProperties` | None | The read tells the number and time of the newest event that the reader last heard of ([above](#when-nothing-comes)) |
| `PrefetchCount`, `PrefetchSizeInBytes`, `CacheEventCount` | `prefetch` | One option, the [read-ahead memory](#options), in bytes. It covers files too |
| `OwnerLevel` | `owner_level` | No option. Only a live receiver has a level. With a coordinator, it is exclusive and the coordinator gives the level. Without one, it never is ([the consumer group](#the-consumer-group)) |
| `EventPosition` | `start_position` | [Where to start](#say-where-to-start). There is no default |

## What is still open

- **How the function for gaps stops [a read of the events alone](#read-only-the-events),** above all in Rust.
- **All names,** the two sides of a gap among them, but for those of the error for a refused Capture file ([decision 0043](../decisions/0043-the-public-error-for-a-refused-capture-file.md)).
- **What the event's type is in a group with several brokers.** Its events share only a position, a time and a body ([EVENT-18](../../spec/event-model.md#the-cores-event)). It waits for the connector interface.
- **Whether the four kinds of item are a closed set.** The Rust sample assumes it: a fifth kind would break every such `match`. If the enum is marked as one that can grow, Rust asks for a catch-all
  arm, and no longer refuses a forgotten gap. To settle when the Rust reader's public types are written.
- **Whether the Rust stream borrows the partition, and whether it is `Send`.** `tokio::spawn` requires a `Send + 'static` future. If the stream borrows a partition, one way is to move the partition into the task and start the read there. Batches and checkpoints need the same answer. To settle at the same time.
- **How a program without a coordinator stores a checkpoint and hands it back.** To settle when the reader can first resume.
- **The other public exception types** ([When a read fails](#when-a-read-fails)), and how a program sees whether another try is worth it.
- **How a program finds out which partitions a hub has,** and learns of a new one.
- **An end for a read,** such as "yesterday, and then stop". A quiet partition may never show that the end has passed.
- **How a start at a sequence number or an offset is kept away from a group,** where it would mean something else in each partition.
- **Which source id the events of a file in memory carry.**
- **Whether Spruit can look up where the Capture files are,** so that the program need not say it ([Attaching](reader.md#attaching)).
- **Whether a hub can be opened with a key or a connection string** ([#34](https://github.com/pcshrosbree/spruit/issues/34)).
- **The call that gives a pooled batch back** (decision 0036).
- **Reading a partition from its files with no hub to name,** and what ends such a read ([#112](https://github.com/pcshrosbree/spruit/issues/112)), and reading them from a folder
  ([#119](https://github.com/pcshrosbree/spruit/issues/119)).

**Decided, but to look at again before the batch type is first published: a file's checkpoint.** [Decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) gives every batch of a file one that a partition refuses. A program with a store of its own can still save it over a
partition's. Without one that could not happen, but then every program that saves checkpoints would have to handle a missing one. After the type is published, changing it breaks programs.
