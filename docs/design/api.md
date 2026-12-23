# A sketch of the public API

> *How a program would use Spruit, in .NET and in Rust side by side: open a partition or a group, say where to start, handle what comes back, set options and stop. The two
> have the same shape, each in its own idiom. A Capture file that a program holds in memory can be read as well, and with the same code. **No name on this page is final.***

> **Status:** a sketch for discussion; nothing here is implemented, and it is no specification. The [decision records](../decisions/README.md) and the
> [specification](../../spec/README.md) win over it. The names follow the rules of [decision 0023](../decisions/0023-naming-rules-for-the-public-interface.md).

Spruit reads a partition's older events from the files that Event Hubs Capture writes to Azure Storage, *the archive*, and its recent ones *live* from the hub. A program sees one stream and
need not know which it is reading. The types for Event Hubs come from `Spruit.EventHubs` or `spruit-eventhubs`, and the rest from `Spruit.Core` or `spruit-core`
([Architecture](architecture.md#proposed-packages)).

## The shape

| A program wants to | .NET | Rust |
| --- | --- | --- |
| Read | `IAsyncEnumerable<StreamItem>` | `Stream<Item = Result<StreamItem, ReadError>>` |
| Tell the four kinds of item apart | A `switch` on the item's type | A `match` on an enum |
| Keep an event | Keep it: by default it owns its memory | Copy it, or keep its batch |
| Learn of an error | The loop throws | The stream yields one `Err`, then ends |
| Stop | Cancel the token, or leave the loop | Drop the stream |

The program asks for each item, and the reader works ahead only as far as its bounded buffers allow. So a slow program slows the reader, and needs to do nothing for it
([decision 0008](../decisions/0008-pull-based-primary-api.md), [invariant 13](invariants.md)).

**Reading is always asynchronous,** from the hub, from storage and from a file on disk, because each of them can make the program wait.

**A read of a hub has no end of its own.** When it has caught up, it waits for new events. It goes on until the program stops it or it fails.

## Read one partition

The `settings` say which hub to read and where its Capture files are ([Options](#options)), and the `credential` gives access to both. In .NET:

```csharp
await using var hub = new EventHub(settings, credential);
PartitionSource partition = hub.Partition("0");

await foreach (StreamItem item in partition.ReadAsync(StartPosition.Earliest, cancellationToken))
{
    switch (item)
    {
        case EventBatch batch:
            foreach (Event e in batch.Events)
            {
                await HandleAsync(e, cancellationToken);
            }

            break;
        case Watermark watermark:
            AdvanceTo(watermark.Time);
            break;
        case ModeChange change:
            Log($"now reading from {change.To}: {change.Reason}");
            break;
        case Gap gap:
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

- **The Rust samples** run inside a tokio runtime, with `std::pin::pin`, `std::time::Duration`, `futures::Stream` and `futures::TryStreamExt` in scope.
- **Every program should look at gaps, and at their reason.** A gap gives its reason and, where known, the sequence numbers and enqueued times of the events on either side. Most say that events may be missing. In a group, the reason
  `source-stalled` says that a partition was passed over; its events can still come. New reasons can be added, so a program has to cope with one that it does not know
  ([ITEM-16 and ITEM-18](../../spec/stream-items.md#gap-items)).
- **Mode changes and watermarks can be ignored.** A watermark promises that no event with an earlier merge time will come, or in a group no event with an earlier release time ([invariant 10](invariants.md)). No stream yields one yet:
  which signals allow it is open ([ITEM-8](../../spec/stream-items.md#watermarks)).
- **The compiler's help differs.** Rust refuses a `match` that forgets a kind of item. C# does not check such a `switch`. Its new union types are checked in a `switch` expression, but they
  need .NET 11, and Spruit also targets .NET 10 ([decision 0005](../decisions/0005-dotnet-sdk-and-targets.md)). The F# package offers a union of its own, which the compiler does check
  ([decision 0015](../decisions/0015-fsharp-package-priorities.md)).
- **Memory** follows [decision 0036](../decisions/0036-who-owns-an-events-memory.md). By default a .NET event can be kept or passed on. With pooled batches, its body is valid only until the batch is
  given back. A Rust event borrows from its batch; `event.to_owned()` gives a copy to keep.

## Say where to start

| Start | Meaning |
| --- | --- |
| Earliest | The oldest event that the archive or the hub holds |
| Newest | The newest end of the partition. Which event comes first is open |
| At a time | Found by enqueued time. Whether an event at exactly that time is included is open |
| At a sequence number N | The first event numbered N or greater. If N is older than anything still held, a gap item comes first. For one partition only, and offered by the Event Hubs package, since a sequence number is Event Hubs' own term |
| From a checkpoint | The event after the saved one, which the reader first looks for again. If neither the archive nor the hub can show that nothing was lost since, a gap item comes first |

The program always says it. There is no default, because a wrong guess either reads years of events or silently leaves them out.
[ITEM-19](../../spec/stream-items.md#starts-and-resumes) has the rules, and says which starts are still open, such as a time before everything that is held.

## Read a group

A group merges the streams of several partitions, also of different hubs, into one ([Partition groups and merge](groups-and-merge.md)). It is read as a partition is. Here `europe` and `asia` are two hubs, opened as above:

```csharp
var group = new PartitionGroup(
    "all-sites",
    [europe.Partition("0"), europe.Partition("1"), asia.Partition("0")],
    StallPolicy.CarryOnAfter(TimeSpan.FromMinutes(5)));

await foreach (StreamItem item in group.ReadAsync(StartPosition.At(since), cancellationToken))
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
- **A partition that fails ends the group's stream,** under both policies ([When a read fails](#when-a-read-fails)).
- **The start applies to each partition.** Each event, gap and mode change carries the id of its partition's source, which is different for partition 0 of two hubs. What the id looks like is open
  ([#34](https://github.com/pcshrosbree/spruit/issues/34)). One batch can hold events of several partitions.
- **A `PartitionSource` can be read, or passed to a group, and no more.** What it does inside is the connector interface, which stays internal
  ([decision 0007](../decisions/0007-connector-interface-stays-internal.md)).
- **A partition group is not an Event Hubs consumer group.** The first names the partitions to merge. The second belongs to the hub, which limits how many can read one partition live in it at once
  ([Switching policy](reader.md#switching-policy)). Reading files takes no such place.

## Stop

- **.NET.** Cancelling the token ends a read that is waiting: the loop throws `OperationCanceledException`, as .NET programs expect. A handler that is running has to watch the token itself. Leaving the loop, with
  `break` or by an exception of the handler, stops the read too, and waits until what it alone used is released. The read obeys the token of the call and also one that the loop brings, as `WithCancellation` and
  `Parallel.ForEachAsync` do.
- **Rust.** Dropping the stream stops the read. `pin!` keeps the stream alive to the end of the enclosing block, so put the loop in a block that ends where reading should stop. A drop cannot wait: the
  clean-up goes on in the background, and needs a runtime that is still running. Whether a `close` that waits is needed is open.
- **Live reads share an AMQP connection per namespace** ([decision 0010](../decisions/0010-amqp-transport.md)). Ending one read leaves the connection available to the others. How hub objects share it and when it closes
  are open.

## When a read fails

**An error is not a gap.** After an error nothing more comes; after a gap the stream can go on. Which failures end a stream, and what the kinds of error are, is open
([#27](https://github.com/pcshrosbree/spruit/issues/27)).

If the program keeps reading and does not cancel, it gets one error, last. Before a group reports a source's error, it releases the events that it still may, each with the mode changes and gaps that follow it, and then yields
the ones left over. So a gap can name an event that the program never received. Cancelling ends the group at once, even if an error is waiting ([MERGE-17](../../spec/merge.md#items-of-the-merged-stream)).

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

- **Which types there are, and exactly what they carry.** An error about a Capture file should say what went wrong, which file if known, and where the fault is if it has a position. It never holds an event's contents
  ([CAP-33](../../spec/capture-file.md#errors)) or a secret, even in an error it wraps. For a blob, it gives the blob's name rather than a signed URL.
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

A program names only what it changes. Several of the default values are still to be chosen.

```csharp
var settings = new EventHubSettings("example.servicebus.windows.net", "orders", captureContainer)
{
    AcceptedLag = TimeSpan.FromMinutes(10),
    IncludeOffset = true,
};
```

```rust
let settings = EventHubSettings::new("example.servicebus.windows.net", "orders", capture_container)
    .accepted_lag(Duration::from_secs(600))
    .include_offset(true);
```

| Option | What it sets | From |
| --- | --- | --- |
| Consumer group | Which of the hub's consumer groups a live read joins | [Switching policy](reader.md#switching-policy) |
| Accepted lag | How far behind the hub the program accepts to be: a target, not a bound. When the reader has read all files, it waits for the next one if that meets the target, and goes live if not, or if the archive has stalled. A read can also start live | [Switching policy](reader.md#switching-policy) |
| Time before a silent live link is checked | When the reader looks in the archive for events that the link did not bring | [Switching policy](reader.md#switching-policy) |
| A file in storage's archive tier | It cannot be read before it is restored. A gap item says so, and this option says whether the reader then goes on or ends with an error. This is no option for a damaged file or an unexpected schema, which have rules of their own ([decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)) | [Archive mode](reader.md#archive-mode) |
| Include the offset | Off by default. The reader keeps it for its own checks in any case | [Decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) |
| Native view | A live event as AMQP delivered it, beside the common view. Off by default, and built later | [Decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) |
| Decoder limits | How large a file's parts may be | [Decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md) |
| Read-ahead memory | How much may be held for a program that is slow, or for a merge | [Invariant 13](invariants.md) |
| Pooled batches, .NET only | Batches in memory that is used again. Rust needs no such option: its batches already own their memory, and events are views of it | [Decision 0036](../decisions/0036-who-owns-an-events-memory.md) |

The two languages differ in form: properties in .NET, methods in Rust. Both let Spruit add an option later without breaking a program.

## Read a file that is in memory

A test, a tool, or a function that a storage event starts can hold a whole Capture file as bytes. There are two ways to read it ([decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)).

**With the handler for a partition.** The asynchronous read gives the same type of item, so one handler serves both. A program opens one source or the other:

```csharp
async Task HandleItemsAsync(IAsyncEnumerable<StreamItem> items)
{
    await foreach (StreamItem item in items)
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
async fn handle_items(items: impl Stream<Item = Result<StreamItem, ReadError>>) -> Result<(), ReadError> {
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
foreach (Event e in CaptureFile.ReadEvents(bytes))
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

- **They give the reader's events,** with the same values and the same checks. A fault ends the read with an error, after the events of every block before it. Whether the asynchronous read gives a gap item before that error is open
  ([#27](https://github.com/pcshrosbree/spruit/issues/27)), so a handler should not assume that a file never gives one. One fault they cannot see: a file that was cut off exactly between two
  blocks looks whole, unless the program knows how long it should be.
- **Decoding keeps the thread busy,** in the asynchronous read too: nothing in it waits. Neither way stops in the middle of a block. The asynchronous read in .NET looks at a cancellation before each batch, and in Rust the program can drop the stream.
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
- **With pooled batches,** the duty to give a batch back passes to whoever accepts it. Each batch is given back exactly once, also one that was refused, or accepted and never handled. The examples use the default form,
  which has no such duty.

A sample that feeds TPL Dataflow may come later.

## What is still open

- **All names.**
- **Whether `StreamItem` names its event's type,** as in `StreamItem<TEvent>`. All events share a few fields, and a connector's own fields are carried separately
  ([decision 0013](../decisions/0013-mixed-broker-groups-through-connectors.md)). Would a type parameter help a program to reach them, also in a group with several brokers? It touches the connector interface, so this page does
  not answer it. It follows from the event model ([#16](https://github.com/pcshrosbree/spruit/issues/16)), and has to be settled before the first release, since adding the parameter later breaks every program.
- **Whether the four kinds of item are a closed set.** The Rust sample assumes it: a fifth kind would break every such `match`. If the enum is marked as one that can grow, Rust asks for a catch-all
  arm, and no longer refuses a forgotten gap. To settle when the Rust reader's public types are written.
- **Whether the Rust stream borrows the partition, and whether it is `Send`.** `tokio::spawn` requires a `Send + 'static` future. If the stream borrows a partition, one way is to move the partition into the task and start the read there. To settle at the same time.
- **How a program without a coordinator stores a checkpoint and hands it back.** To settle when the reader can first resume.
- **The public exception types** ([When a read fails](#when-a-read-fails)).
- **What a program gives for the Capture settings:** they can be read from Azure or given by hand ([Attaching](reader.md#attaching)).
- **The consumer group's default,** and whether a reader without a coordinator asks for exclusive access.
- **Credentials in .NET.** Rust uses `azure_identity` ([decision 0011](../decisions/0011-rust-runtime-and-credentials.md)); no record says what .NET takes.
- **The call that gives a pooled batch back** (decision 0036).
- **Reading a partition from its files alone,** with a hub named or without one, and what ends such a read ([#112](https://github.com/pcshrosbree/spruit/issues/112)), and reading them from a folder
  ([#119](https://github.com/pcshrosbree/spruit/issues/119)).
