# A sketch of the public API

> *How a program would use Spruit, in .NET and in Rust side by side. There are two layers. In the first, the program loops over a partition or a group itself, as batches of events or as every kind of item. In the second, it describes the job in a plan, and Spruit runs it and stops it in order. **No name on this page is final, except where a decision record settles it.***

> **Status:** a sketch for discussion, and no specification. Three parts exist so far. The first is [the calls that give the events of one Capture file](#read-a-file-that-is-in-memory), with their event and their errors: the plain ones, from a local disk or from its bytes, and in .NET an asynchronous one for a local disk. The second is [the read of an event's own number](#read-an-events-number). The third, in .NET, is [the numbering of the events that a program sends by itself](#number-the-events-that-you-send). The [decision records](../decisions/README.md) and the
> [specification](../../spec/README.md) win over it. The names follow the rules of [decision 0023](../decisions/0023-naming-rules-for-the-public-interface.md).
> The names for opening a hub and reading it are those of [decision 0092](../decisions/0092-names-for-opening-a-hub-and-reading-it.md), and those for retries of [decision 0094](../decisions/0094-names-for-retries-and-the-waits-that-spruit-brings-along.md). They can still change until the first release. Where the page says ***record to come***, the shape is agreed and its decision record is still missing. [A list](#what-waits-for-a-record) is near the end.

Spruit reads a partition's older events from the *files* that Event Hubs Capture writes to Azure Storage, and its recent ones *live* from the hub. A program sees one stream and
need not know which it is reading. The types for Event Hubs come from `Spruit.EventHubs` or `spruit-eventhubs`, and the rest from `Spruit.Core` or `spruit-core`
([Architecture](architecture.md#proposed-packages)).

## The shape

| A program wants to | .NET | Rust |
| --- | --- | --- |
| Read the events, with a rule for gaps | `source.ReadBatchesAsync(start, onGap)` | `source.read_batches(start, on_gap)` |
| Read every kind of item | `source.ReadItemsAsync(start)` | `source.read_items(start)` |
| Give a read of files only an end | `read.Until(End.CaughtUp)` | `read.until(End::CaughtUp)` |
| Hand over the whole job | `plan.RunAsync(handler)` | `plan.run(stop, handler)` |
| Hand over the job, and keep a loop of its own | `plan.RunEachAsync(loop)` | `plan.run_each(stop, run_loop)` |
| Keep an event | Keep it: by default it owns its memory | Copy it, or keep its batch |
| Learn of an error | The loop or the run call throws | The next batch or the run call is an `Err` |
| Stop | Cancel the token, or leave the loop | Drop the reader. A plan takes a stop signal |

**Which layer?** A loop of your own fits a tool, a test, or a program that keeps its checkpoints in a place of its own. A plan fits a service that keeps running: it knows where to resume and saves in the right order. It uses only what the first layer offers
([decision 0008](../decisions/0008-pull-based-primary-api.md)).

The program asks for each batch or item, and the reader works ahead only as far as its bounded buffers allow. So a slow program slows the reader, and needs to do nothing for it
([invariant 13](invariants.md)).

**Spruit's own reads from the hub and from storage are always asynchronous,** because each of them can make the program wait. A Capture file on a local disk has a plain call, which blocks the thread while it reads ([decision 0080](../decisions/0080-a-capture-file-is-read-from-a-local-disk.md)). In .NET there is an asynchronous one too ([decision 0082](../decisions/0082-more-ways-to-read-one-capture-file.md)).

**A read of a hub ends normally by itself only if the program asks for that.** Otherwise, a read that has caught up waits for new events. It goes on until the program stops it or it fails. For a read of files only, the program can ask for the end ["caught up"](#end-when-caught-up).

## Read one partition

The `settings` say which hub to read, and where its Capture files are or that it has none ([Options](#options)). The `credential` signs in to the hub and to the storage, as far as the read uses them. It is a `TokenCredential`, the type of Azure's own libraries ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)). In .NET:

```csharp
await using var hub = new EventHub(settings, credential);
EventHubPartition partition = hub.Partition("0");
```

In Rust:

```rust
let hub = EventHub::new(settings, credential)?;
let partition = hub.partition("0");
```

**The type of a read names the event's type,** here `EventHubsEvent`, so the compiler knows every field of an event ([decision 0045](../decisions/0045-the-event-model.md)). In Rust, where the batch owns the data and an event is a view of it, the parameter says whose events they are; its exact form is open. In .NET, both reads return a `StreamRead<TItem>`, in Rust a `BatchReader` or an `ItemReader`.

**Until Spruit can read the live hub,** opening a hub fails unless its settings say files only, with `askHub` off ([below](#which-source-a-read-uses)).

**The Rust samples** run inside a tokio runtime, with `std::time::Duration`, `futures::Stream` and `futures::TryStreamExt` in scope.

### Read only the events

Most programs want the events and a rule for gaps ([decision 0050](../decisions/0050-an-events-read-beside-the-combined-one.md)):

```csharp
await foreach (EventBatch<EventHubsEvent> batch in partition.ReadBatchesAsync(Start.EarliestAvailable, Gaps.Stop, cancellationToken))
{
    foreach (EventHubsEvent e in batch)
    {
        await HandleAsync(e, cancellationToken);
    }
}
```

```rust
let mut batches = partition.read_batches(Start::EarliestAvailable, gaps::stop);

while let Some(batch) = batches.next_batch().await? {
    for event in batch.events() {
        handle(&event).await?;
    }
}
```

- **The batches are those of the full stream,** in the same order, each with its checkpoint. The reader's errors are the same too, and so is a cancellation.
- **The rule for gaps has to be given.** `Gaps.Stop` ends the read at the first gap, with an error that carries it ([When a read fails](#when-a-read-fails), [decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md)). A program that wants to go on gives a function, which receives the gap and answers `GapAction.Continue` or `GapAction.Stop`:

  ```csharp
  GapAction ReportAndGoOn(Gap<EventHubsEvent> gap)
  {
      Report(gap);
      return GapAction.Continue;
  }

  var batches = partition.ReadBatchesAsync(Start.EarliestAvailable, ReportAndGoOn, cancellationToken);
  ```

  ```rust
  let mut batches = partition.read_batches(Start::EarliestAvailable, |gap| {
      report(gap);
      GapAction::Continue
  });
  ```

  The function answers at once, in every language: it cannot wait for anything ([decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md)). A program that has to wait at a gap, for example to ask another service, [reads every item](#read-every-item) instead.
- **The function runs where the gap stands,** while the program asks for the next batch, and the read waits for it. That can be before the first batch, just before an error, or when no further batch comes. Deal with a gap before you save a later checkpoint: after a restart from there, it may not be reported again. A program that needs a lasting record of each gap reads every item, and writes it when the gap comes.
- **In .NET, an exception of the function ends the read too.** It comes out where the program asks for the next batch, and an error of the reader that would have come next is not seen.
- **Mode changes and watermarks are left out.** A program that needs them reads every item.
- **Filtering the full stream for batches is not the same:** that drops the gaps without a word.
- **The Rust reader is a value that owns its session,** and a `Stream` of batches as well. The samples assume that it needs no `pin!` and can move into a spawned task. Whether it can keep that is settled with the first code ([What is still open](#what-is-still-open)).

### Read every item

The other read gives four kinds of item: event batches, watermarks, mode changes and gaps ([invariant 9](invariants.md)).

```csharp
await foreach (StreamItem<EventHubsEvent> item in partition.ReadItemsAsync(Start.EarliestAvailable, cancellationToken))
{
    switch (item)
    {
        case EventBatch<EventHubsEvent> batch:
            await HandleAllAsync(batch, cancellationToken);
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

```rust
let mut items = partition.read_items(Start::EarliestAvailable);

while let Some(item) = items.try_next().await? {
    match item {
        StreamItem::Events(batch) => handle_all(&batch).await?,
        StreamItem::Watermark(watermark) => advance_to(watermark.time),
        StreamItem::ModeChange(change) => log(change.to, change.reason),
        StreamItem::Gap(gap) => report(&gap),
    }
}
```

- **The four kinds are a closed set** ([decision 0061](../decisions/0061-the-stream-item-is-a-closed-type.md)). Rust refuses a `match` that forgets one.
- **In C#, the compiler can help only in a `switch` *expression*, and only with C# 15, the default for .NET 11.** The four kinds derive from `StreamItem<TEvent>`, and on .NET 11 that class is a union too. A `switch` expression with an arm for each kind and no other then builds without a warning, and gives one if a kind is forgotten. An arm for anything else turns that off. On .NET 10 it gives a warning in both cases, so add a last arm that throws. For both targets, put that arm between `#if !NET11_0_OR_GREATER` and `#endif`. A `switch` statement like the one above is never checked for a forgotten kind.
- **In C#, every kind names the event's type,** also the three that hold no event. In Rust, only the item and the batch do ([decision 0045](../decisions/0045-the-event-model.md)).
- **Mode changes and watermarks can be ignored.** A mode change also says which origin it leaves. A watermark promises that no event with an earlier merge time will come, or in a group no event with an earlier release time ([invariant 10](invariants.md)). No stream yields one yet:
  which signals allow it is open ([ITEM-8](../../spec/stream-items.md#watermarks)).
- **Memory** follows [decision 0036](../decisions/0036-who-owns-an-events-memory.md). By default a .NET event can be kept or passed on. With pooled batches, its body is valid only until the batch is
  given back, and a copy of the event alone still points at the same memory: to keep such an event, copy its body and whatever else it borrows. A Rust event borrows from its batch; `event.to_owned()` gives a copy to keep.

### What a gap says

- **Every program should look at gaps, and at their reason.** Every reason but one says that events may be missing. In a group, `source-stalled` says that a partition was passed over; its events can still come, and such a gap never has a `NextFound`. `gap.MayHaveMissingEvents` is false for that reason alone, and true for any that is added later, so
  a program can cope with one that it does not know ([ITEM-16 and ITEM-18](../../spec/stream-items.md#gap-items)).
- **A gap has two sides:** `LastKnown`, the last event known before it, and `NextFound`, the first one found after it. Each gives a sequence number and, if known, an enqueued time. **Either side can be missing,** and the type says so. Without `LastKnown`, nothing earlier is
  known. Without `NextFound`, the reason is `event-unreadable`, or `position-unproven` after a look in the hub, or the reader had found nothing later in the origin that it checked, or could not tell which event comes next, or that event has no usable sequence number or time. In the last case an error follows. When one comes after all, no second gap reports the same break. (A `source-stalled` gap never has one: it reports a delay.) The specification calls the two
  *last known* and *next found*. A gap that reports that the requested sequence number is older than anything still held names that number too. For `AfterSequenceNumber(n)` that is n + 1.
- **A gap item that is due comes out before the error that ends the read of a partition,** also if that error is a lack of memory ([decision 0200](../decisions/0200-which-error-ends-a-read-when-several-wait.md)). It is due once all checks that it needs are complete and everything in front of it has come out. So if memory runs out for the events in front of it, it doesn't come. An item that belongs to the event behind it, as at a jump in a live read, comes with that event or not at all. A program that reads again can hear of the same gap twice. In Rust, what this says of memory holds only where Spruit itself asks for it. Elsewhere, an allocation that fails ends the process.
- **The reason `position-mismatch` means that a source does not fit what the reader knows of the partition.** Mostly, two events share one number, with another enqueued time ([decision 0062](../decisions/0062-another-event-under-the-same-number.md)). When the reader finds this and knows which event is right, it goes on only in a source that confirms that event. It delivers nothing from a source that disagrees until a check finds its place there. If neither source confirms the event in time, or nothing tells which event is right, the read ends with an error. The events that may be missing can have any number, so do not work out a range from the two sides. `NextFound` is missing if the reader has no event in hand to deliver, or if the read ends. A read of files only also gives this reason if it does not find its checkpoint's event, and meets one with a lower number, a usable offset and a time more than ten seconds after that event's. The files then seem to hold two histories of the partition, as when a hub was deleted and made again under the same name, and the read always ends ([decision 0097](../decisions/0097-capture-files-can-hold-two-histories.md)). A read of files and hub that compares the first event of each at a start or a resume also gives it, and ends, if the hub's one has a lower number and a time more than ten seconds after that of the files' one ([decision 0162](../decisions/0162-another-history-at-a-start-or-a-resume.md)).
- **The reason `position-unproven` means that the reader has probably found its place, and cannot prove it** ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)). It looked for the last event that it delivered, or for the checkpoint's event, and found one with the same number and time and another offset. On a hub with a second region, that is so for the same event. Nothing is known to be missing, and the read goes on. The two sides say only where the reader goes on, and not where events may be missing. If it found the event in the hub, there is a `NextFound` only if that event itself comes out next ([decision 0169](../decisions/0169-a-probable-match-in-the-hub-names-no-next-event.md)). `MayHaveMissingEvents` is true for it, since it could be another event after all.
  - **A program that stops at every gap stops here too.** With a second region, that can be each time the reader joins the files and the hub, and at a restart. To go on, the program's function answers `GapAction.Continue` for this reason.
  - **A read of files only can give it too,** at a restart from a checkpoint that was saved in a live read.
- **The reason `event-unreadable` means that the hub holds an event that Spruit cannot read** ([decision 0113](../decisions/0113-a-live-message-that-is-wrong-inside.md)). Its message is wrong inside, so that nobody can tell where one of its parts ends, or what it is. Or it has more properties than Spruit takes ([decision 0123](../decisions/0123-limits-of-a-live-read.md)). Whoever may send to a hub can bring that about, and nobody can mend a message in the hub. We don't know whether a hub ever delivers one.
  - **`gap.UnreadableEvent` names the event,** in Rust `unreadable_event`: its sequence number and its enqueued time. The item stands for this one event alone. It never has a `NextFound`, also if a later event is there, since it comes at once.
  - **A program that stops at every gap stops here too,** and after a restart again, if the read comes to the event again. To go past such events, and stop at other gaps, its function answers `GapAction.Continue` for this reason. The program then doesn't get the event, unless the read goes over to the files before it has given a later one, and they hold this event in good form.
  - **The item needs the event's number, time and offset.** If one of them can't be used, because the message is wrong before Spruit has read all three, or because one is there twice or has wrong contents, the read normally ends with an error instead.
- **The reason `files-continuity-unproven` means that events are possibly missing between two Capture files** ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)). When a read goes on from the last event of one file to the first event of a later one, and that is more than one higher, a file may be missing, or the hub skipped a number. The files cannot show which.
  - **There can be false alarms,** and a program that stops at every gap stops at the same place each time. A program can go on at this reason and stop at others.
  - **The size of the step** says nothing about how many events are missing. Inside a file, a skipped number alone gives no gap item. In a live read, it normally makes the reader ask the hub, and a gap item can follow ([decision 0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md)).
  - **The comparison can't show what is missing before the first event that is compared, or after the last file.** It begins with the first event that is due from the files, or with the event after which the read goes on, once the reader has found it in the files.
  - **It gives way to other reasons.** If the reader remembers an event of the hub that it is about to pass, the reason is `known-event-missing`. A break that has been reported gets no second item.
- **If events may be missing, nothing later in the stream clears the gap.** New events do not show that none was lost. The two times are clues only: enqueued times can go backwards, so a missing event can belong to a day outside them. So keep
  every daily report that the gap could affect marked as uncertain.

## What an event holds

An event has its sequence number, enqueued time, partition key, properties and body, and its *origin*, files or live. [The event model](../../spec/event-model.md) has all its fields. A program sees them in a *common view*. The common view is the same from the files and live, as far as decisions [0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) and
[0045](../decisions/0045-the-event-model.md) cover a value, apart from the origin itself, the offset, which can differ with a second region, and the unsigned number below. For bodies, that is plain data and a string sent as an AMQP value. The
price is that a live event, too, is shown with the types that Capture keeps:

- **Some application properties change their type.** A boolean or a small integer becomes a 64-bit integer, a `float` a `double`, and a UUID or an ordinary timestamp text.
- **Some are left out,** among them `decimal128`, lists, maps and timestamps outside the years 1 to 9999. The event's properties then say that something was dropped.
- **So are values with wrong contents,** such as a text that is not UTF-8, and entries whose key is no text or has wrong contents ([decision 0113](../decisions/0113-a-live-message-that-is-wrong-inside.md)). An entry in the list of dropped keys can stand for such keys and have no key itself ([EVENT-21](../../spec/event-model.md#what-cannot-be-kept) has the rule). `DroppedKey.Key` is then `null` in .NET, and `key` is `None` in Rust. So far only the internal readers of live messages make such an entry. For Capture's files, a wrong text still ends the read today.
- **A program can ask whether one property is there, absent, or was dropped.** That is `FindProperty` on the event in .NET, and `find_property` in Rust. `TryGetValue` and `get` say only whether the value is there.
- **One wrong value cannot be noticed.** An unsigned 64-bit property above the signed maximum is dropped live, and comes from the files as a negative number, without a sign that it is wrong.
- **Three types can stop Capture.** In our trials, one value of each stopped it for the partition, both as an application property and as the message body (an AMQP value section): a `decimal32`, a `decimal64`, and an AMQP `char` above U+FFFF. Avoid
  them in both places when Capture is on ([Known limitations](known-limitations.md)).
- **The native view keeps what the hub delivered,** which can still differ from what was sent. It is an option, for live events only.
- **A Kafka key that is not text gives a partition key only by chance.** If an event has the binary annotation `x-opt-kafka-key`, whoever set it, its partition key is that key read as UTF-8. If the bytes are not valid UTF-8, it has no partition key. If your keys are numbers or other bytes, read the annotation itself.
- **The body can be missing,** which is not the same as an empty one. In .NET, `Body` is then empty and `HasBody` is false. In Rust, `body()` is `None`.
- **Within one read of a partition, sequence numbers rise, with holes.** Never expect `last + 1`, never count events by subtracting, and never compare numbers of two partitions, or from before and after a hub was made again ([invariant 3](invariants.md)).

It also has more than one time:

| Time | What it is | What it is for |
| --- | --- | --- |
| Enqueued time | When the hub took the event. It can go backwards within a partition, though we saw no such step in our trials | Reporting when an event reached the hub |
| Merge time | The running maximum of the enqueued times of events admitted to this partition's stream. It never goes backwards. [Decision 0026](../decisions/0026-merge-time-is-a-running-maximum.md) says where the maximum starts on resume | A partition's watermarks, and the order of a group that waits |
| Release time | In a group: the merge time, or a later one after the group has passed over the partition ([decision 0033](../decisions/0033-a-group-that-carries-on.md)) | A group's order and watermarks |

So no watermark says that a day by *enqueued* time is complete. In a group that carries on, none says it of a day by *merge* time either.

## Say where to start

The program always says it. There is no default, because a wrong guess either reads years of events or silently leaves them out.
[Decision 0055](../decisions/0055-where-a-read-can-start.md) and [ITEM-19](../../spec/stream-items.md#starts-and-resumes) have the rules. The names are those of [decision 0092](../decisions/0092-names-for-opening-a-hub-and-reading-it.md). The older decision and the specification have others for the same starts:

| Start | Meaning | In decision 0055 |
| --- | --- | --- |
| `Start.EarliestAvailable` | The oldest event that the files or the hub holds. That can be years back | `Earliest` |
| `Start.FromNow` | The first event after the end that the hub reports for this start. With files only, the first after the end of the files | `Newest` |
| `Start.AtEnqueuedTime(t)` | The first event, in the partition's order, enqueued at that time or later. A finer time is rounded up to a whole millisecond. For later than T, ask for the first whole millisecond after T. A time before everything still held starts at the oldest event; a time that lies ahead waits, unless the read [ends when caught up](#end-when-caught-up) | `At` |
| `Start.Resume(checkpoint)` | The event after the saved one, which the reader first looks for again. If the reader goes on without having established that nothing was lost since, a gap item comes first. The read can also end with an error instead. A checkpoint from before the first event can also say *at* an event: if the reader finds that one, it gives it first. Or it holds a start, which is made again | From a checkpoint |
| `PartitionStart.AtSequenceNumber(n)` | The first event numbered N or greater. If N is older than anything still held, a gap item comes first. If [a request to storage](#when-storage-does-not-answer) has failed, the read can end with an error instead | `AtSequenceNumber` |
| `PartitionStart.AfterSequenceNumber(n)` | The same as at N + 1, with the same gap if that is older than anything still held. A start after the highest possible number is refused | `AfterSequenceNumber` |
| `PartitionStart.AtOffset(text, number)`, `AfterOffset(text, number)`. The number can be left out | The event with that offset, or the one after it. Offsets can come again, after a forced promotion or in a hub that was deleted and made again. With the offset alone, the first event that has it counts, and nothing says so if it is the wrong one. With the event's sequence number, only an event that has both counts, and in the files the first one, in their order ([decision 0119](../decisions/0119-a-start-at-an-offset-can-carry-the-number.md)). In a hub made again, both can come again ([run](../../spikes/results/hub-made-again-run.md#starts-at-a-saved-place)), so it can be another event all the same. A checkpoint is safer, since it has the time too. If the reader does not find the event, or if a failed [request to storage](#when-storage-does-not-answer) leaves the search without something that it still needs, the read ends with an error. The reader looks in the hub first, so it opens a receiver for the search, unless it reads files only. On files it can be slow, since the reader has to look through them | `AtOffset { offset, sequence_number }`, `AfterOffset { offset, sequence_number }`. The number is an `Option`, and `None` leaves it out |

- **The name says whether the given event is included,** so there is no flag.
- **A start is no filter.** From the first event on, every later one follows, even one with an earlier enqueued time.
- **A sequence number or an offset is for one partition,** since it means something else in each. Those starts have a type of their own, which only a partition's reads take. A group or a plan that is given one does not compile. Both are Event Hubs' own terms, so the type is in the Event Hubs package.
- **A program that may have no checkpoint yet** chooses its start itself, for example `saved is null ? Start.EarliestAvailable : Start.Resume(saved)` in C#.
- **For a read of [files only](#which-source-a-read-uses),** every row takes its events from the files alone, whatever the hub holds. On a resume *after* an event, if the file that may hold it cannot be read and the files show no later event, the reader asks the hub whether the checkpoint's event is still the newest, provided `askHub` is on (below, [decision 0076](../decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)). On a resume from a checkpoint that names an event, it waits while the files have not reached that event, unless the read [ends when caught up](#end-when-caught-up). If the files have passed it without holding it, a gap item comes first, unless one already covers that break. If [a request to storage](#when-storage-does-not-answer) has failed, the read can end with an error instead. On a resume *after* an event, there is also no gap item if the next event has exactly the next number and is the first in its file ([decision 0076](../decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), [decision 0139](../decisions/0139-the-next-event-has-to-be-the-first-in-its-file.md)). A start at a sequence number goes by the last file that begins with that number or a lower one. If that is a file of a later history of the partition, the read does not look at the earlier one, unless a failed request keeps Spruit from learning the number with which the later file begins ([decision 0134](../decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md)). On a resume, if the files seem to hold another history of the partition, the read ends instead ([decision 0097](../decisions/0097-capture-files-can-hold-two-histories.md)).
- **If the reader has not found the event of a start yet, a restart makes the start again.** Its first event can then be a later one, if the hub has removed events meanwhile, and no gap item says so ([decision 0066](../decisions/0066-a-checkpoint-can-hold-a-start.md)). That is so for the earliest event and for a time, and for `Start.FromNow` on a partition that has never held an event. A start at a sequence number normally gives its usual gap item if the number is by then older than anything still held.
- **A start at the oldest event that the hub itself still holds,** `HubStart.EarliestInHub`, is planned for people who leave Microsoft's Event Processor (*record to come*).

## Read a group

A group merges the streams of several partitions, also of different hubs, into one ([Partition groups and merge](groups-and-merge.md)). It has the same two reads as a partition. Here `europe` and `asia` are two hubs, opened as above:

```csharp
var group = PartitionGroup.Merge(
    "all-sites",
    [europe.Partition("0"), europe.Partition("1"), asia.Partition("0")],
    whenStalled: StallPolicy.CarryOnAfter(TimeSpan.FromMinutes(5)));

await foreach (var batch in group.ReadBatchesAsync(Start.AtEnqueuedTime(since), ReportAndGoOn, cancellationToken))
{
    await HandleAllAsync(batch, cancellationToken);
}
```

```rust
let group = PartitionGroup::merge(
    "all-sites",
    [europe.partition("0"), europe.partition("1"), asia.partition("0")],
    StallPolicy::CarryOnAfter(Duration::from_secs(300)),
);
let mut batches = group.read_batches(Start::AtEnqueuedTime(since), report_and_go_on);

while let Some(batch) = batches.next_batch().await? {
    handle_all(&batch).await?;
}
```

- **The stall policy has to be given,** because either choice costs something ([Stall policy](groups-and-merge.md#stall-policy)):
  - *Wait* gives the events in the same order on every replay from the same checkpoints over the same events. But one quiet partition can hold up the group without limit.
  - *Carry on* acts when the merge has held events for the set time without being able to release one. Time in which the program asks for nothing does not count. It then passes over the partitions that hold
    it up, and says so with a gap item for each. Their events can come later, with a later *release time* that keeps this run in order, and a replay can give another order.
- **When a quiet partition comes back,** its next event makes it count again, and no item says so. A long backlog can then hold up the others. If it holds the group up again for the set time, another gap follows.
- **A gap keeps its place among its own partition's events,** and that says nothing about time: another partition's event can come before it, although its enqueued time lies between the gap's two. Under *wait*, a gap behind an event that is held back waits with it
  ([MERGE-16](../../spec/merge.md#items-of-the-merged-stream)).
- **A partition that fails ends the group's stream,** under both policies, once the merge has received the failure ([When a read fails](#when-a-read-fails)).
- **The start applies to each partition:** the earliest event, the end, a time, or each partition's own checkpoint. Each event, gap and mode change carries the id of its partition's source, which is different for partition 0 of two hubs. What the id looks like is open
  ([#34](https://github.com/pcshrosbree/spruit/issues/34)). One batch can hold events of several partitions.
- **One rule for gaps serves the whole group.** A gap names its partition's source.
- **The order goes by the hubs' clocks.** Two hubs' clocks can disagree, so the order of their events need not be the one in which things happened ([invariant 12](invariants.md)).
- **Nobody outside Spruit can write a source.** A program can name the type of a partition, a group, and what a plan reads. But Spruit's classes are closed, and a group and a plan take only those. For tests in .NET there is an interface with the two reads, which a program can implement ([Test a program](#test-a-program)). What a source does inside is the connector interface, which stays internal
  ([decision 0007](../decisions/0007-connector-interface-stays-internal.md)).
- **A partition group is not an Event Hubs consumer group.** The first names the partitions to merge. The second belongs to the hub, which limits how many can read one partition live in it at once
  ([The consumer group](#the-consumer-group)). Reading files takes no such place.

## When nothing comes

A program can take control back when nothing has come for a while, for example to write out what it has gathered or to save its checkpoint, and then go on with the same read. Nothing is lost or repeated by that ([decision 0056](../decisions/0056-a-wait-limit-and-how-far-behind-a-read-is.md)).

In .NET, the read takes a limit:

```csharp
var read = partition.ReadBatchesAsync(start, Gaps.Stop, cancellationToken);

await foreach (var next in read.WithWaitLimit(TimeSpan.FromSeconds(30)))
{
    if (next.TryGetItem(out var batch))
    {
        await HandleAllAsync(batch, cancellationToken);
    }
    else
    {
        await FlushAsync(cancellationToken);
        Log($"newest event heard of: {read.NewestKnown?.SequenceNumber}");
    }
}
```

In Rust, it is the usual `timeout` of tokio around the next batch:

```rust
loop {
    match tokio::time::timeout(Duration::from_secs(30), batches.next_batch()).await {
        Err(_) => flush().await?,
        Ok(batch) => match batch? {
            Some(batch) => handle_all(&batch).await?,
            None => break,
        },
    }
}
```

- **The limit measures the time since the program asked** and got no answer. That does not show that the partition was quiet: the reader may be opening a file or connecting again. Nor does it mean that the reader has caught up.
- **In .NET, a time-out holds no batch to read by mistake.** `TryGetItem` is the only way to the batch.
- **In .NET, do not write this by hand** with `WaitAsync` around `MoveNextAsync`. Asking again while the first request is pending can lose events, repeat them, or end the process.
- **In Rust, a wait that is dropped loses nothing.** The reader keeps what it has taken, not the future of `next_batch`.
- **It never takes the place of an error that is due.** Items that come before the error still come first.
- **It works for a partition and a group, and for both reads.** With batches, a gap does not start the limit again, and the function for gaps does not run while the program handles a time-out. A group that carries on goes on measuring its stall through a time-out.
- **A program can also ask the read how far the partition goes,** as the reader last heard: the sequence number and the enqueued time of its newest event, and when the reader heard them. The answer comes at once, sends no request, and can be old. It is empty if the reader has heard nothing, as in a read of files only that may not ask the hub. For a group, the program asks for one partition. In Rust, where the waiting call holds the reader, the program takes a small handle from it before the loop; its form is open.

## End when caught up

A job that fills a table once, or takes what is new each night, should finish by itself. A read of [files only](#which-source-a-read-uses) can be given an end for that, `End.CaughtUp` ([decision 0064](../decisions/0064-a-read-can-end-when-it-has-caught-up.md)). In a [plan](#run-a-plan) it is the field `Until`. Outside a plan, a program calls `Until` on the read, before the loop starts ([decision 0092](../decisions/0092-names-for-opening-a-hub-and-reading-it.md)):

```csharp
var batches = partition.ReadBatchesAsync(Start.EarliestAvailable, Gaps.Stop, cancellationToken).Until(End.CaughtUp);
```

```rust
let mut batches = partition.read_batches(Start::EarliestAvailable, gaps::stop).until(End::CaughtUp);
```

- **Both kinds of read have it,** for a partition and for a group. Without it, a read of files only waits for the next file.
- **Once the loop has begun, it is too late,** even if no batch has come yet. In .NET, it begins with the call of `GetAsyncEnumerator`, which `await foreach` makes first. `Until` then throws an `InvalidOperationException`, and the loop goes on unchanged. In Rust, it begins when the reader is first polled for a batch or an item. `until` returns the reader itself, so the error comes with the next request, and after it nothing more.

- **The reader lists each partition's files once, when the read starts.** For this read, those are all the files there are. Where another read would wait for a later file, this one ends normally: the loop finishes in .NET, and the next batch is `None` in Rust.
- **A list that the reader can't get in full is an error,** and so is one that takes too long. That limit is open ([#28](https://github.com/pcshrosbree/spruit/issues/28)). In every read, a list whose pages go round in a circle, or that has more than 10 million files of the partition, is an error too, however fast it comes ([decision 0111](../decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)). A long list comes in pages, so it need not show the files of one single moment.
- **"Caught up" means that list, and not the hub.** Events that Capture has not written yet are missing: those of its last window, and more if Capture is late or has stalled. The read does not report such a stall, and nothing shows that a file is missing after the last one in the list. So a normal end does not prove that all files were there.
- **Nothing else ends the read normally,** no silence and no time-out. It can end without an event, if the start lies ahead of the list: at a later time or number, or at a checkpoint that the files have not reached. An offset that is not found stays an error, and so does a file whose fault ends any other read.
- **A later read can resume from the checkpoint,** with a list of its own. A file that turns up late, with events from before the checkpoint, is not read then either.
- **In a group, each partition has its own end.** One that has ended, and has no event waiting, no longer holds the others back. The group ends when all of them have ended and everything they gave has come out. Several such reads, one after the other, can give a group's events in another order than one long read.
- **A run ends when all its assignments are finished:** each has reached its end, the handler or loop has returned without an error, and every save that is due or has begun is stored. The end causes no save of its own. A loop that returns after it has received this end does not ask the run to stop.
- **Two things are refused for now,** before anything is read: this end for a hub that is not read as files only, and this end together with a coordinator.

## Run a plan

> **Status of this section:** [Decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md) has the rules of a run, and lists what it leaves open. Nothing of it is built.

A plan says what a job reads, where a first run starts, what happens at a gap, and where progress is kept. Spruit then runs it:

```csharp
var plan = new ReadPlan<EventHubsEvent>
{
    Source = hub.Partition("0"),
    FirstStart = Start.EarliestAvailable,
    OnGap = Gaps.Stop,
    Progress = Progress.In(store),
};

await plan.RunAsync(HandleAllAsync, cancellationToken);
```

```rust
let plan = ReadPlan {
    source: hub.partition("0"),
    first_start: Start::EarliestAvailable,
    on_gap: gaps::stop,
    progress: Progress::In(&store),
    until: None,
};

plan.run(stop, |batch| async move { handle_all(&batch).await }).await?;
```

The four fields are required: the compiler refuses a plan that leaves one out. The fifth, an [end](#end-when-caught-up), is optional in .NET. In Rust it is `None`, or `Some(End::CaughtUp)`.

The handler is written once. To run it elsewhere, change the plan:

| From one partition in one process to | What changes |
| --- | --- |
| A test or a tool that saves nothing | `Progress = Progress.NotSaved` |
| Two hubs in one order | `Source = PartitionGroup.Merge(...)` |
| Every partition of a hub, in one process | `Source = hub.EachPartition()`. How Spruit learns which partitions there are is open ([#145](https://github.com/pcshrosbree/spruit/issues/145)) |
| Several groups | `Source = Sources.Each(groupA, groupB)` |
| Several copies of the service | `Progress = Progress.Shared(coordinator)`, and a named [consumer group](#the-consumer-group) for each hub that is not read as files only. It comes with the [coordinator](coordination.md) of stage 4 of the [roadmap](../../ROADMAP.md) |
| A backfill that finishes | `Until = End.CaughtUp`, with [files only](#which-source-a-read-uses) in the settings of each hub ([End when caught up](#end-when-caught-up)) |

Each partition or group that a run reads is an *assignment*. One assignment is handled in order; different ones are handled at the same time.

### With a loop of your own

A program that keeps something for each assignment, saves in its own rhythm, uses a wait limit, or wants every item, gives a loop in place of a handler:

```csharp
await plan.RunEachAsync(async (assignment, stop) =>
{
    var totals = new Totals();                 // for this assignment alone
    await foreach (var batch in assignment.ReadBatchesAsync(stop))
    {
        totals.Add(batch);
        await totals.FlushAsync(stop);
        await assignment.SaveAsync(batch.Checkpoint, stop);
    }
}, cancellationToken);
```

```rust
plan.run_each(stop, |mut assignment| async move {
    let mut totals = Totals::default();        // for this assignment alone
    while let Some(batch) = assignment.next_batch().await? {
        totals.add(&batch);
        totals.flush().await?;
        assignment.save(batch.checkpoint()).await?;
    }
    Ok(())
})
.await?;
```

- **In Rust, the assignment itself gives the next batch.** A stream that borrowed it would stand in the way of the save.
- **In Rust, a run takes a closure that returns a future,** for a loop and for a handler. The closure gets its batch or its assignment as its own, and not borrowed. An `async` closure that borrows from its surroundings does not do: in a trial, such a run could not be moved into a spawned task.
- **`assignment.ReadItemsAsync(stop)`** gives every item. The program then sees each gap itself, and the plan's rule for gaps is not used.
- **With `Progress.NotSaved`, a save does nothing,** so the same loop runs in a test.

### What a run promises

- **With a handler, Spruit saves after the handler has finished,** and before it hands over the next batch. It saves nothing for a batch whose handler failed. With a loop, the program saves. Either way an event can come again after a restart ([invariant 14](invariants.md)).
- **Finish only when the work is safe** ([decision 0105](../decisions/0105-what-spruit-promises-about-delivery.md)). If a handler only passes a batch on, to a queue in memory or a task of its own, and returns, the checkpoint that Spruit saves is ahead of the work. In a loop, the same happens if the program saves too early. Once such a checkpoint is stored, a restart can pass over unfinished work, and nothing reports it.
- **The first start is for a partition without a saved place,** also inside a group. For a partition that the store knows, a changed first start does nothing: to begin elsewhere, remove its checkpoint. If the store does not answer, the run fails. It never takes that for a first run.
- **If the store has nothing for a partition, the run saves a first checkpoint for its assignment** before it hands over anything from it or calls the function for gaps. For a partition that has given no event yet, a checkpoint holds where its read begins ([decision 0066](../decisions/0066-a-checkpoint-can-hold-a-start.md)): after an event, at an event, or as a start to make again. So once that checkpoint is stored, a restart does not forget a quiet partition of a group. Nor does it move a start at the newest event, as long as the checkpoint names that event.
- **With `Start.FromNow`, a run that keeps progress needs the last event.** If the reader cannot learn it, the run cannot begin. If the hub is asked and gives no answer in time, no read begins, with a run or without ([below](#when-the-connection-to-the-hub-breaks)). "This partition has never held an event" is an answer. If the partition has never held one, or for files only, if the files hold none, the checkpoint holds a start at the earliest event instead. That start can still move, until a checkpoint that names an event is stored.
- **A failure ends the whole run,** with every assignment: an error that leaves the handler or the loop, an error of the read, a gap at which the rule says stop, a store that does not answer at the start, or a save that is not known to be stored. The others stop in order, and the first failure comes out of the run call. Two errors that leave the program's code are no failure: the cancellation that Spruit causes when a set time runs out, and the refused save of a lost assignment.
- **A lost assignment ends alone,** when a coordinator has given it to another copy of the service. It stops in the same two steps as a run, with a set time of its own. A busy handler finishes, but its batch is not saved. A save already under way gets its outcome. If it is not known to be stored, the whole run fails, and every later attempt to save for this assignment gets the same error. Otherwise, later saves are refused at once and the run goes on, even without any assignment.
- **A loop that returns without an error while its assignment is still active,** and has not reached its [end](#end-when-caught-up), asks the whole run to stop.

### What a save can do

| Outcome | What the program sees | What follows |
| --- | --- | --- |
| Stored | The call returns | The read goes on |
| Refused: another owner has the assignment, and nothing was stored | An error with a type of its own. Only a coordinator can give it | This assignment ends. The others go on |
| Not known to be stored: the store gave up without confirming it, for any other reason than the one above. An attempt may have been stored, or the store may know that none was | Another error with a type of its own, which carries the checkpoint | **The whole run ends,** even if the program catches the error. No further save is made for that assignment in this run |
| Cut off: the time for a stop ran out | In .NET a cancellation, in Rust nothing. The checkpoint may have been stored | Spruit cancels the work that is left. In .NET it still waits for the program's code to return. If only a lost assignment was stopping, the others go on |

- **A loop saves only checkpoints of batches that its assignment gave it,** one save at a time, and never an earlier one than it has saved.
- **A program can give up waiting for a save,** for example with a time limit of its own. The save goes on, and its outcome still counts. In Rust, a program can also drop the save itself: its outcome is then not known, as in the third row.
- **A write that arrives late never replaces a newer checkpoint.** Every store has to see to that.
- **An assignment can also end while a save is on its way.** The save can still return as stored; the next read says that the assignment has ended, and why.
- **A run never tries a save again.** Another try is the store's work, where each one is counted and reported, and where a program can change how it is done. So one lasting fault of the store stops all assignments of that run, and the host has to start that run again. Events that were handled and not saved can come again.

## Stop

- **.NET.** Cancelling the token ends a read that is waiting: the loop throws `OperationCanceledException`, as .NET programs expect. A handler that is running has to watch the token itself. Leaving the loop, with
  `break` or by an exception of the handler, stops the read too, and waits until what it alone used is released. The read obeys the token of the call and also one that the loop brings, as `WithCancellation` and
  `Parallel.ForEachAsync` do. In a read from storage, if Spruit has all bytes of the block that it is working on, and they [still count](#when-storage-does-not-answer), its events that are due still come out first, with any gap before them, and a fault in it is reported. Spruit begins no other block. If bytes of the block are missing, the read ends at once ([decision 0104](../decisions/0104-rare-moments-of-a-storage-request.md)).
- **Rust.** Dropping the reader stops the read. Leaving the loop does not, as long as the reader lives on outside it: put both in a block that ends where reading should stop, or call `drop`. A drop cannot wait: the
  clean-up goes on in the background, and needs a runtime that is still running. Whether a `close` that waits is needed is open.
- **A plan stops in order** ([decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md)). Its token in .NET, or its stop signal in Rust, ends each assignment's loop **normally**: `await foreach` finishes, and `next_batch` returns `None`. So the code after the loop can write out what it holds and save a last time. A handler that is busy finishes its batch, and Spruit saves it. When a set time has run out, Spruit cancels what is left: in .NET through the token that the handler or the loop was given, and it waits for them to return; in Rust by dropping them. A read outside a plan goes on as the first two points say ([ITEM-21](../../spec/stream-items.md#what-is-not-an-item)).
- **The run call gives the first failure,** if there was one, also one during the stop. Otherwise it gives a cancellation if the set time for stopping the run ran out, and returns normally if not. The set time of a lost assignment does not count here.
- **An assignment says why it ended,** so that a program does not take a stop for the end of the data.
- **The code after a loop is not a place for what must happen.** An exception that leaves the loop passes it by.
- **Live reads share an AMQP connection per namespace** ([decision 0010](../decisions/0010-amqp-transport.md)), if their hubs were given the same object as their first credential, and connect in the same way ([decision 0101](../decisions/0101-how-spruit-connects.md)). In Rust, the reads also have to run in the same runtime when they look for a connection. Hub objects find a connection to share through one table for the whole process. A read keeps its connection for as long as it needs the hub, also while it waits between two tries. Ending one read leaves the connection available to the others, and when the last one lets go of it, Spruit begins to close it at once. No read waits for that. In Rust, the closing can have to wait until the connection's runtime runs again or ends ([decision 0138](../decisions/0138-when-a-shared-connection-to-a-hub-closes.md)).

## When a read fails

**An error is not a gap.** After an error nothing more comes; after a gap the stream can go on. A Capture file that the reader needs and cannot read [ends the read](#a-file-that-cannot-be-read). So does, as a rule, a live message whose sequence number, enqueued time or offset cannot be used ([decision 0069](../decisions/0069-the-good-events-before-a-bad-one-are-delivered.md)). If only its time or its offset can't be used, some reads go on past it ([decision 0191](../decisions/0191-more-events-are-remembered.md)). A failed [request to storage](#when-storage-does-not-answer) that the read needs ends it too, with exceptions while Spruit looks for the start or looks in the files after a live read has lost its place. So do [some failures of the live hub](#when-the-connection-to-the-hub-breaks). Which others end a stream is open
([#27](https://github.com/pcshrosbree/spruit/issues/27)).

**A read that stops at a gap by the program's own rule ends with an error of its own type** ([decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md)), which carries the gap: `ReadStoppedAtGapException` in .NET, `ReadError::StoppedAtGap` in Rust. It comes in the place of the next batch.

**A read also ends with an error of its own type if two events share one number and the reader cannot tell where to go on** ([decision 0062](../decisions/0062-another-event-under-the-same-number.md)). A read of files only also ends with it if the files seem to hold another history of the partition ([decision 0097](../decisions/0097-capture-files-can-hold-two-histories.md)). A read of files and hub also ends with this error when the reader compares their first events at a start or a resume and finds that the hub's event has a lower sequence number but was enqueued more than ten seconds later ([decision 0162](../decisions/0162-another-history-at-a-start-or-a-resume.md)). In this case and the files-only case just described, the two events in the error have different numbers. For each such disagreement that still stands, the error names the source and gives the event that the reader knew and the other one, by sequence number, offset and enqueued time, without their contents. If the reader knew neither, it gives both and their sources. The gap item with the reason `position-mismatch` comes when the disagreement is found. That can be long before the error, and no second one comes with it. If the reader then has a failure of the program's own retry strategy or a lack of memory in hand, the read ends with that error instead, and with the strategy's failure if both are so ([decision 0200](../decisions/0200-which-error-ends-a-read-when-several-wait.md)).

**If the read of a partition has several errors in hand when it ends, the program gets the first of these** ([decision 0200](../decisions/0200-which-error-ends-a-read-when-several-wait.md)): a sign that the partition may have another history, a failure of the program's own retry strategy, a lack of memory, any other error. Only errors with which the read would otherwise end are compared. It makes no difference which came first, and the read doesn't wait for one of them. Besides the gap item just described, there are two such signs: the hub refuses the place of the read, or a sequence number doesn't rise. If the program specifies a starting offset and the hub refuses it, that refusal is no such sign. A sign goes first, since a later read may never meet it again. So where this page says that the program gets one of these errors, that holds only if none that goes before it is in hand. The search for a new start behind a file that can't be used is an exception (below). If there is no memory even to give what should come, the read ends with the lack of memory. An error that gives way is to show in Spruit's log and metrics. Neither library does that yet.

If the program keeps reading and does not cancel, it gets one error, last. Before a group reports a source's error, it yields the mode changes and gaps that are due. Then it releases the events that it still may, each with the mode changes and gaps that follow it. It gives up the other events that it
holds, and yields the mode changes and gaps that are left. Once the merge receives an item that breaks a partition's promise about its times, it releases no further events. There is one exception. If the merge has already decided to pass over one or more quiet partitions and has not yet released the next event, it finishes yielding their gap items and releases that one event. So a gap's `LastKnown` can be an event that the program never received. Cancelling ends the group at once, even if an error is waiting ([MERGE-17](../../spec/merge.md#items-of-the-merged-stream)).

| How the program reads | What it gets when a read fails and nothing was cancelled |
| --- | --- |
| .NET, `await foreach` | The reader's exception, from the wait for the next batch or item |
| .NET, through Rx (`Spruit.Reactive`) | `OnError`, with the reader's exception |
| .NET, `await Parallel.ForEachAsync` ([below](#several-workers)) | The reader's exception. If a handler failed as well, `await` gives one of them, and the task's `Exception` can hold both |
| .NET, a plan | The reader's exception, from the run call |
| Rust | An `Err` with a `ReadError`, and then nothing more. A plan's run call returns an `Err` too |

A .NET program can also meet the exception inside another one. On a task that has failed, `Wait()` throws an `AggregateException` and `Exception` holds one. On a channel whose writer completed it with an error, `ReadAsync`
first returns the items that are still queued, and then throws a `ChannelClosedException` with the error inside.

**A program has to be able to name every type that Spruit throws.** So no exception of Spruit's or of a library that it uses may come out of it with a type that is internal to a package: a program could catch that only by a base type, in the worst case `Exception`. Where a
standard .NET type says what went wrong, such as `IOException`, Spruit uses it. In Rust the stream's error type is part of its signature.

**Open:**

- **Which other types there are, and exactly what they carry,** among them those for [a file that cannot be read](#a-file-that-cannot-be-read). What those have to say is settled there. An event that cannot be used gives [the error for a refused Capture file](#read-a-file-that-is-in-memory), with kinds of its own. The other types, and their fields, are not settled. Settled are the two above, though the second has no name yet, and the error for a refused Capture file. That one says what is wrong, which file if known, and where the fault is if it has a position
  ([decision 0043](../decisions/0043-the-public-error-for-a-refused-capture-file.md)). No error of Spruit's holds an event's contents or a secret, even in an error it wraps
  ([CAP-33](../../spec/capture-file.md#errors) says so for this one). The exception is an error of a stream of the program's own: if Spruit reports it, it comes out unchanged, in Rust inside `ReadError::Io` ([decision 0082](../decisions/0082-more-ways-to-read-one-capture-file.md), point 10).
- **How a program tells a failure of the reader from one of its own.** A type that both can throw, such as `IOException`, does not say which failed.

To settle before the reader first throws one to a program.

### A file that cannot be read

If the reader needs a Capture file and cannot read it, the read ends with an error ([decision 0070](../decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)). The good events before the fault come first, unless memory runs out for their block ([decision 0200](../decisions/0200-which-error-ends-a-read-when-several-wait.md)). If a block was decoded and one of its events cannot be used, that includes the good events before it in the same block ([decision 0069](../decisions/0069-the-good-events-before-a-bad-one-are-delivered.md)). A block that cannot be decoded gives nothing. An event that passes the checks can still be damaged, since a block has no checksum. In the middle of a read, there is no setting to go on behind such a file. For a damaged file, an option to do that is planned ([roadmap](../../ROADMAP.md#later)).

**Two starts can do without a file that is in the archive tier or damaged.** A resume after an event goes on if something else shows that no event is missing. If nothing does, `ResumePastUnreadableFiles` (`resume_past_unreadable_files` in Rust), a setting of the hub that is off by default, lets the resume go on with a gap item. It is for files that cannot be read, and not for a request that has failed. Sound events in that file can then be lost. On a resume at an event, that event itself can be among them ([decision 0076](../decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)). A start at the newest event of a read of files only begins with a gap item, with or without the setting ([decision 0075](../decisions/0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md)).

Not every such file is needed. A start at a sequence number can rule out earlier files ([ITEM-22](../../spec/stream-items.md#what-is-not-an-item)). A search for an offset passes over a file that is damaged, gone, in the archive tier or forbidden, and goes on in the next one. But the read ends if a failed [request to storage](#when-storage-does-not-answer) leaves the search without something that it still needs, for example because the request has run out of time ([decision 0093](../decisions/0093-more-exact-rules-for-waiting-and-trying-again.md), [decision 0134](../decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md)). If storage does not answer in time in a check that the reader makes by choice, the read goes on. What another failure of a file means there is open.

The error is of one of three kinds, so that a program can tell what helps:

| Kind | For example | What helps |
| --- | --- | --- |
| A request failed | The network, throttling, storage that does not answer | Another try. The reader may have tried again itself |
| Somebody has to act | Storage refuses the right, the file is in the archive tier, a request for a part of a file gets a 404 that does not say that the file has gone, an answer of storage is not what Spruit asked for, or the file goes over a limit that the program set | Another try, but only after that |
| The file cannot be used | It is damaged, its schema is refused, an event in it cannot be used, or it has changed or gone since it was listed | A new read, if it has changed or gone. Otherwise the file has to be mended or replaced |

- **The failure gives no gap item,** except at the two starts above. If a check had already found a break, the gap item for that comes first. At a start in the files, [a failed request to storage](#when-storage-does-not-answer) can keep it back.
- **The error says where the fault is:** the file, if its name is known and may be given, and the position in it, if the fault has one. For an event that cannot be used, it gives the block, the event's place in it and its sequence number. It holds nothing of an event's contents.
- **It names the last event that the read delivered,** by its sequence number, if there is one. In a group that is the partition's own read, and the group may have given that event up.
- **For a file that cannot be used, it also gives a number at which a new read can start behind the file,** if the reader finds one. A read of one partition gets on with `PartitionStart.AtSequenceNumber(n)`. It gives up every event before that number that the program has not had, and does not report that. Where the numbers begin again from one file to the next, it is that later file's own first number, and can be equal to or lower than numbers that the program has had ([decision 0097](../decisions/0097-capture-files-can-hold-two-histories.md)). A program that drops the numbers it has seen would then lose events.
- **A group and a plan cannot get past the file that way,** since they take no start at a number. Started again, they stop again if they need the same file, until it is mended or a sound copy is in its place. Whether a read that may go live takes the remaining events from the hub is open ([#114](https://github.com/pcshrosbree/spruit/issues/114)).
- **If the list of files is complete and no name in it matches the format, that is no error.** The reader takes the list of files as empty, and warns once.

## Remember the place

Each batch gives the checkpoint that stands after its last event. (If a read of files only cannot learn a partition's end for `Start.FromNow`, because a file cannot be read, an ordinary group read gives no checkpoint until it has delivered an event from every such partition.) The program saves it when it has *handled* that batch and everything before it, not when it has received them. After a restart
it can get events again that it handled after its last checkpoint ([invariant 14](invariants.md)). [A plan](#run-a-plan) with a handler does this for the program. In a loop of your own:

```csharp
await HandleAllAsync(batch, cancellationToken);
await SaveAsync(batch.Checkpoint, cancellationToken);
```

```rust
handle_all(&batch).await?;
save(batch.checkpoint()).await?;
```

And at the next start, `Start.Resume(saved)`.

- **A checkpoint is more than a number:** it holds what the reader needs to find the event again, or to make the start again, and to keep the merge's order ([Coordination and checkpoints](coordination.md#checkpoints)). A program stores it whole. The samples here save a partition's; a file's
  [cannot resume one](#read-a-file-that-is-in-memory).
- **A group's checkpoint** has a part for each partition, saved together. A partition that has given nothing since the last checkpoint keeps the part it had, if that names an event. One that has never given an event has a part too:
  the event after which or at which its read began, or a start to make again ([decision 0066](../decisions/0066-a-checkpoint-can-hold-a-start.md)).
- **How a checkpoint becomes text or bytes, and is read back,** is open. It is to have one form for both languages. So is what a store has to offer for `Progress.In(store)`. Where several instances share the work, the
  [coordinator](coordination.md) keeps the checkpoints. Its API comes with stage 4 of the [roadmap](../../ROADMAP.md) and is not sketched here.

## Options

The settings of a hub are plain data: names, an address and choices, without a client or a credential, and with no place for a secret ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)). Spruit checks what the names, address and blob name format may contain when the program sets them. It checks before reading that it has the options the read needs. So they can come from a configuration file, and a test can use the ones that the program uses. A program has to give the namespace and the hub, and to say where Capture writes or choose `Files.None`. Beyond those, a program names only what it changes. Several of the default values are still to be chosen.

```csharp
var settings = new EventHubSettings(
    "example.servicebus.windows.net",
    "orders",
    Files.Capture(new Uri("https://example.blob.core.windows.net/orders-capture")))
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
    Files::capture("https://example.blob.core.windows.net/orders-capture")?,
)?
.consumer_group("order-reports")?
.read_from(ReadFrom::FilesFirst { accepted_lag: Duration::from_secs(600) })
.include_offset(true);
```

- **The settings always say where Capture writes, or that the hub has no Capture.** `Files.Capture` takes the address of the container that Capture writes to, and the format of the blob names if it is not Capture's default (in Rust with the method `name_format`). A format is refused if a part of it between two slashes, or the part before the first one, is only `.` or `..`, since an address with such a name means another file ([decision 0111](../decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)). It is refused too if it has a control character, such as a line break at its end ([decision 0122](../decisions/0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md)). `Files.None` is for [a hub without Capture](#a-hub-without-capture), and does not mean that there are no files yet. A program that says neither gets an error.
- **The credential is given where the hub is made.** It serves the hub and its storage, whichever of them the read uses. If storage needs another identity, the program gives a second one, as `storageCredential` in .NET and with the method `storage_credential` in Rust, and Spruit then never uses the first for storage. Hubs of one namespace share an AMQP connection only if they were given the same object as their first credential, and if they [connect in the same way](#how-spruit-connects). *The same object* is the object itself, and not an equal one. In Rust, an `Arc` and its clones point to the same object ([decision 0138](../decisions/0138-when-a-shared-connection-to-a-hub-closes.md)). The one for storage plays no part in that.
- **The namespace and the container's address decide who receives the tokens,** so take neither from somebody whom you do not trust. The address has to begin with `https://` and holds no signature, user name or password. [Another host to connect to](#how-spruit-connects) does not change that: the certificate still has to be valid for the namespace's name.

| Option | What it sets | From |
| --- | --- | --- |
| Consumer group: `ConsumerGroup`, `consumer_group` | The hub's consumer group that a live read joins. A question to the hub over HTTPS names it too. Without a coordinator the default is `$Default`; with one, the program has to name the group, unless it reads files only ([below](#the-consumer-group)) | [Decision 0052](../decisions/0052-the-consumer-group-of-a-live-read.md) |
| Source: `ReadFrom`, `read_from` | Files first with an accepted lag, live first with or without a limit, or files only ([below](#which-source-a-read-uses)) | [Decision 0053](../decisions/0053-which-source-a-read-uses.md) |
| Files that cannot be read: `ResumePastUnreadableFiles`, `resume_past_unreadable_files` | Whether a resume may go past a file that is in the archive tier or damaged, with a gap item. Off by default | [Decision 0076](../decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) |
| Port 443: `UseWebSockets`, `use_web_sockets` | Every AMQP connection runs over WebSockets, on port 443. Off by default: TCP on port 5671, which never goes through a proxy ([below](#how-spruit-connects)) | [Decision 0101](../decisions/0101-how-spruit-connects.md) |
| Proxy: `Proxy`, `proxy` | Whether storage, questions over HTTPS and AMQP over WebSockets go through an HTTP proxy. AMQP over TCP never does. By default it follows the environment ([below](#how-spruit-connects)) | [Decision 0101](../decisions/0101-how-spruit-connects.md) |
| Another host: `ConnectTo`, `connect_to` | A host to connect to in the place of the namespace's, such as a gateway. A name or an IP address, without a port ([below](#how-spruit-connects)) | [Decision 0101](../decisions/0101-how-spruit-connects.md) |
| Return to the files | For files first only. By how much time a live read may fall behind the partition's newest event before the reader checks whether it can go back to files | [Switching policy](reader.md#switching-policy) |
| Set times | How long the reader waits for an answer, and how long a source may be silent ([below](#the-readers-set-times)) | [Decision 0067](../decisions/0067-the-readers-set-times.md) |
| Limit for storage: `StorageTimeout`, `storage_timeout` | How long Spruit tries to get something from storage. Five minutes by default ([below](#when-storage-does-not-answer)) | [Decision 0085](../decisions/0085-how-long-spruit-waits-for-storage.md) |
| Limit for the hub: `HubTimeout`, `hub_timeout` | How long Spruit tries to open the hub, or to find its place there again after a break. Five minutes by default ([below](#when-the-connection-to-the-hub-breaks)) | [Decision 0110](../decisions/0110-when-a-live-reads-connection-to-the-hub-breaks.md) |
| The offset: `IncludeOffset`, `include_offset` | Whether an event has its offset. Off by default. The reader keeps it for its own checks in any case | [Decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) |
| Native view | A live event as AMQP delivered it, beside the common view. Off by default, and built later | [Decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) |
| Decoder limits | How large a file's parts may be, also for [a file in memory](#read-a-file-that-is-in-memory) | [Decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md) |
| Read-ahead memory | How much may be held for a program that is slow, or for a merge | [Invariant 13](invariants.md) |
| Pooled batches, .NET only | Batches in memory that is used again. The program gives each batch back, once, and copies what it wants to keep. Rust needs no such option: its batches already own their memory, and events are views of it | [Decision 0036](../decisions/0036-who-owns-an-events-memory.md) |

The two languages differ in form: properties in .NET, methods in Rust. Both let Spruit add an option later without breaking a program.

### Which source a read uses

| Choice | .NET | Rust |
| --- | --- | --- |
| Files first | `ReadFrom.FilesFirst(acceptedLag)` | `ReadFrom::FilesFirst { accepted_lag }` |
| Live first | `ReadFrom.LiveFirst(within)` or `ReadFrom.LiveFirst()` | `ReadFrom::LiveFirst { within }`, an `Option` |
| Files only | `ReadFrom.FilesOnly(askHub)` | `ReadFrom::FilesOnly { ask_hub }` |

[Decision 0053](../decisions/0053-which-source-a-read-uses.md) has the rules:

- **Files first** is the default, except for [a hub without Capture](#a-hub-without-capture). The reader takes files wherever they hold what the program asked for. When they run out, it waits for the next one if that keeps it within the accepted lag, and otherwise tries to go live. It also tries to go live if Capture has stalled, whatever the lag, with one exception below. The lag is a target and not a bound.
- **Live first** is for a program that wants the hub's own history rather than the files. The reader tries to go live at once. With `within`, it reads files until it is within that time of the partition's newest event, or until they run out. If only the hub holds the event or the checkpoint to start at, it begins live in any case. If a check by choice finds that the hub does not hold its position, it goes on with the files and tries again later. If it loses its place while it is live, decisions [0057](../decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) and [0194](../decisions/0194-the-hubs-next-event-can-come-before-the-one-in-the-files.md) say where it goes on. While it is live, it holds a receiver and takes its share of the hub's egress. If Capture has stalled, it tries to go live whatever the limit, with the same exception.
- **Files only** never opens a receiver, so it joins no [consumer group](#the-consumer-group). It waits for new files for as long as the program lets it, unless it has an [end](#end-when-caught-up), and misses what never reaches a file. `Start.EarliestAvailable` is the first event in the files, even if the hub holds older ones. In a read without an end and with `askHub` on, a later event in the hub can show that Capture has stalled, and a gap item says so. Without that, missing events can go unnoticed. Spruit asks the hub over HTTPS which event is the partition's newest, because Microsoft documents that request, and because a read of files only then needs no AMQP connection. The request is old: Microsoft lists it on a page marked "(classic)", and does not say how long it will stay. For now, Spruit has no other way to ask ([decision 0077](../decisions/0077-how-the-reader-asks-the-hub.md)).
- **The exception is a hub that disagrees.** Once a check has found another event there under the reader's number, the reader delivers no events of the hub until a check finds its place there. If Capture stalls, it checks the hub again. If the hub disagrees then, the read ends with an error ([When a read fails](#when-a-read-fails)).
- **Both times are measured against the partition's newest event,** not against the clock.
- **To change the choice,** stop, and start again from the last checkpoint. It cannot be changed during a read.

**The first builds can read files only.** As long as that is so, opening a hub whose reads would need the live hub is an error ([decision 0092](../decisions/0092-names-for-opening-a-hub-and-reading-it.md)): with files first, with live first, with files only and `askHub` on, and without a choice, since each default needs the live hub. The error names the setting, and says to choose files only with `askHub` off. For `Files.None` that would not help, so the error says that such a hub cannot be read yet. The examples on this page that choose files first have to wait for the live reader.

### A hub without Capture

With `Files.None`, the hub is the only source ([decision 0063](../decisions/0063-a-hub-without-capture.md)):

- **Every read is live.** Live first is the default and the only choice, and its limit `within` has no effect. With files first or files only, opening the hub fails.
- **History reaches back only as far as the hub keeps its events.** `Start.EarliestAvailable` is the oldest event that the hub still holds.
- **The reader asks storage for nothing,** and needs no access to it.
- **Gaps are reported here too:** if the event of a checkpoint has expired in the hub, a gap item normally comes first. If the hub has another event under its number, the read ends with an error after the gap item, since there is no other source to go on in.
- **It can be in a group** with hubs that have Capture.
- **A checkpoint can still be used after this setting has changed.** If it holds a start to make again, that start can then find another first event, without a gap item. And if Capture was off for a time, its files can lack events of that time. If a read goes from a file before it to one after it, and the numbers rise by more than one there, that is [a possible gap](#what-a-gap-says). Otherwise the missing events can go unnoticed.
- **Spruit takes the program's word for it.** If a hub does have Capture and the program says `Files.None`, the files are ignored, and nothing says so.

**Here, only the hub can show that a link has fallen silent.** If the program names a Capture location, a later event in the files can show it too. Without one, the reader asks the hub for its newest event after the [silence time of the live link](#the-readers-set-times) ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)):

- **If the hub names the last event that the reader got,** the reader takes the partition as quiet. Nothing says so, and a group that waits for quiet partitions waits.
- **If it names a later one,** the reader normally opens a new receiver at its place. If nothing comes there within the answer time, a gap item says that events may be missing, and the read goes on. That one item covers everything up to the next event, also over a break.
- **Some losses stay without a sign.** The hub can give no answer, or an old one that still names the last event. And at a start at the earliest event, silence alone brings no gap item before the first event ([Known limitations](known-limitations.md#retention-is-not-an-exact-age)).

### The reader's set times

Silence alone never shows that an event is missing. But the reader has to decide when silence is a reason to look elsewhere, and when to stop waiting for an answer. It has four times for that ([decision 0067](../decisions/0067-the-readers-set-times.md)):

| Time | What it limits |
| --- | --- |
| **Answer time** | How long the reader waits for a source in a check by choice, in a search for an offset in the hub, when it has lost its place, or when it asks the hub how far a partition goes. When the read goes live because Capture has stalled, each receiver has this much time from the moment at which it is open |
| **Silence of the live link** | How long an ordinary live read may bring no event before the reader looks for a later one: in the files if it may use them, and in the hub if they show none |
| **Silence of the files** | How long a read that goes on may get no later event from the files, although the reader knows of one, before Capture counts as stalled. If a read of files only knows of no later event, it logs a warning when no file has arrived for this long |
| **Check interval** | How soon the reader may check the same source again for a switch by choice, after a check that got no answer or found no later event. If the reader then asks the hub for its newest event, the interval begins after that question ([decision 0192](../decisions/0192-the-reader-asks-the-hub-if-a-check-brings-nothing.md)). It goes on delivering meanwhile |

- **Each has a default,** so a program need not set any. For the silence of the live link, it is one minute, and each partition adds a share of up to half a minute that it draws anew for each silence ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)). No measurement stands behind that, and it can change. The other values are not chosen yet, because nothing has been measured that they could rest on.
- **A program can read the value that holds,** a default too. So a [test](testing-programs.md) can move its clock past it.
- **All partitions of a hub have the same settings, and each counts for itself.** A silence counts only while the reader waits for the source and has room. So a slow program does not look like a stall.
- **They do not end every wait.** After Capture has stalled, the hub's receiver can bring nothing, and the hub can give no useful answer when it is asked for its newest event. As long as that is so, the switch to live waits. An event, a useful answer or a new file can end the wait. To open the receiver, [the limit for the hub](#when-the-connection-to-the-hub-breaks) holds ([decision 0187](../decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)).
- **They can change what a program gets:** when it hears of a stall, and which source an event comes from. If an answer comes too late, the reader can go on in the other source with a gap item, although the events were still there.
- **The silence of the files has to be longer than Capture's window,** with room for writing, finding and reading the file. Otherwise healthy Capture looks stalled. Spruit cannot check that, since it may not know the window.
- **No value means "at once" or "never".** Spruit refuses a value outside the range when the program sets it.

These are not among them: the accepted lag and the limit of live first, how long a group waits for a quiet partition, the program's own [wait limit](#when-nothing-comes), the time that a run has to stop, [the limit for storage](#when-storage-does-not-answer), and [the one for the hub](#when-the-connection-to-the-hub-breaks).

### When storage does not answer

Spruit tries again if storage is busy, does not answer or breaks off, for five minutes by default. [Decision 0085](../decisions/0085-how-long-spruit-waits-for-storage.md) has the rules, and [ITEM-24](../../spec/stream-items.md#requests-to-storage) their exact form. A program can set another time, or say that it wants no limit. The time has to be longer than zero and, in .NET, at most about 49 days. Spruit checks it when the program sets it:

```csharp
StorageTimeout = TimeSpan.FromMinutes(2),   // Timeout.InfiniteTimeSpan for no limit
```

```rust
.storage_timeout(Some(Duration::from_secs(120)))?   // None for no limit
```

- **It holds for each request to storage.** The [answer time](#the-readers-set-times) limits a check, or a search in the hub, as a whole. Where both count, the one that ends first decides.
- **It is no limit for a read.** Waiting for a new event or a new file has none: a quiet hub is no outage. A program that has something to do meanwhile sets a [wait limit](#when-nothing-comes).
- **The time begins when the program asks for an item that needs the answer,** or when that shows later, and then runs on, whatever the program does. A part that Spruit fetches ahead has a time of its own, which begins when there is room for it, and a failure there is no error. If the program comes to need that part, the full time begins.
- **A try has failed after 30 seconds without a byte.** The time to connect and to wait for the first byte counts too. In Rust, all headers of the answer have to come within these 30 seconds, and after that no piece of the body may take longer ([decision 0111](../decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md)). Fetching a token has no such time, since a person may be signing in. So if there is no valid token, a sign-in that hangs can use up the whole limit, and no warning comes as long as no try has failed ([decision 0093](../decisions/0093-more-exact-rules-for-waiting-and-trying-again.md)).
- **If the token for storage has less than five minutes left,** Spruit tries once to get a new one before the next try, for at most 30 seconds. If that brings none, or if the strategy holds the attempt back, a request uses a valid token if Spruit holds one as the request goes on, as a rule the old one. A new token that ends no later than the old one does not take its place. After each fetch that went out, the next early one normally begins 30 seconds later at the earliest, whatever the fetch brought. The 30 seconds count from its end or, if a token came, from when Spruit got it. A request that has 30 seconds or less left of its limit neither begins nor joins such an early fetch. So while the old token is valid, a read goes on through a short outage of the sign-in service. If that service is silent, a read can stand still for up to 30 seconds in every minute, and a person who has to sign in just then may have to begin anew. In Rust, a credential that blocks its thread can't be cut off, so the read can stand still for longer. Once Spruit has seen that the old token has run out, or storage has refused it, the 30 seconds no longer hold. An attempt that is under way then goes on, within the limit of each request that waits for it ([decision 0107](../decisions/0107-when-spruit-fetches-a-new-token-for-storage.md), [decision 0133](../decisions/0133-more-rare-moments-of-a-token.md), [decision 0144](../decisions/0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md)).
- **The default waits** double from at most one second up to 30, each with a random part.
- **If storage asks for a longer wait,** Spruit waits that long and a random time more. The random part is at most a fifth of storage's wait and has to leave ten seconds. If storage's wait leaves less than that, Spruit adds nothing.
- **Near the end of the time,** with 10.5 seconds or more left, Spruit shortens a wait that would leave less than ten, so that ten seconds are left for another try. Spruit never waits for less than storage asks for: if the shortened wait would be less, Spruit waits exactly as long as storage named. If the wait would then end at the limit or after it, the request fails at once ([decision 0093](../decisions/0093-more-exact-rules-for-waiting-and-trying-again.md)).
- **If a try ends with storage's status 401, and the token had already run out** by the machine's clock when the try went out, Spruit can try again with another one, once per request. The same single chance is there if Spruit knew by then that storage had refused that token to another request. This does not apply to a part that Spruit is only fetching ahead. A wait that storage names with that refusal does not count ([decision 0133](../decisions/0133-more-rare-moments-of-a-token.md), [decision 0146](../decisions/0146-which-token-a-request-to-storage-goes-out-with.md)).
- **When the time is up,** the request has failed. An answer that has arrived whole normally still counts if Spruit has not yet acted on the end of the time or on a cancellation. A cancellation goes before every error of the request that has not come out yet. In .NET, a lack of memory is an exception: it normally goes before the cancellation ([decision 0130](../decisions/0130-more-exact-rules-for-reading-files-from-storage.md)). But once Spruit has given a try up, because of a cancellation or because the time is up, nothing that the try still brings counts, not even a lack of memory ([decision 0137](../decisions/0137-when-memory-runs-out-or-spruit-makes-a-mistake.md)). A cancellation also does not replace an exception of the program's own strategy, if the read needs the request ([decision 0099](../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md), [decision 0104](../decisions/0104-rare-moments-of-a-storage-request.md)). If Spruit sees that the last try failed in a way that allows no other one, the error says so, also if the time is up by then. The same holds if the strategy gives up when the time is up. If the read cannot do without the answer, it ends with [an error](#a-file-that-cannot-be-read), after the events that are due before it. The error says how long and how often Spruit tried, and is never an `OperationCanceledException`. If only a check by choice needed the answer, the read goes on.
- **If a mistake in Spruit itself stops a request to storage,** Spruit does not try again. If the read needs the request, it ends with an error, after the events that are due: in .NET with the exception of that mistake, in Rust with an error of a kind of its own. In .NET, an answer that has arrived whole is not used if the mistake comes before Spruit has settled how the request ends. There, a cancellation goes before the mistake until the program has heard of the mistake. Without a cancellation, the end of the time goes before it, but only if the time is up when Spruit settles how the request ends. That is after an `Ended` that was still due. If the program does not get the mistake as an error, it shows in the log and in a count in Spruit's metrics ([decision 0137](../decisions/0137-when-memory-runs-out-or-spruit-makes-a-mistake.md)). The fetch of a token has rules of its own ([decision 0132](../decisions/0132-when-a-fault-stops-the-fetch-of-a-token.md)).
- **If a request to storage fails while Spruit looks for the start in the files,** and another try could have helped, the search goes on, since another file can be enough. That holds for a start at a sequence number, at the newest event of the files, and at a checkpoint that names an event. But the first such failure starts one more limit, as long as that of one request, and all further requests of the search share it. If it runs out, the program gets the error of the request that started it, and no events. With the default limit, an outage thus ends the search after ten minutes at most, counted from the moment when the search needed that request. The search can take longer if the program's own strategy does not return. If it ends at a file that cannot be used, the error can come later still, since Spruit then looks for a number behind that file. Without a limit, an outage can hold the search up for ever. A search for an offset or a time doesn't go on in this way: if it still lacks something that it needs, the read ends with the error of that request ([decision 0130](../decisions/0130-more-exact-rules-for-reading-files-from-storage.md), [decision 0134](../decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md)).
- **Before a read of files only says that its start is missing, Spruit asks again.** That holds for a start at a sequence number and at a checkpoint that names an event. Before a gap item that says that the start is or may be missing, and before an error for a fault in a file, Spruit asks once more for the files whose request had failed and whose answer it still needs. It stops as soon as the read can begin without such a gap item or fault. If such a file still does not answer, and no other file settles the matter, the read ends with an error, without an event and without the gap item that this page names for such a start. At the newest event of the files, Spruit asks for no file again, and the read normally ends with the error of the failed request ([decision 0134](../decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md)).
- **Once the start is found, a request that was sent for the search does not end a read of files only by itself,** if it failed in a way in which another try could have helped. If the read then needs the missing bytes, Spruit asks for them once more, with a new limit. So an outage can show later, as a rule by up to that limit, after the events that were due ([decision 0134](../decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md)).
- **Spruit does not try again to get a token until it has got one once.** The same holds for finding the storage account's name. So a missing sign-in or a mistyped name shows at once. A name server that does not answer is another matter: Spruit tries again, where the system tells it from a name that does not exist. Spruit remembers for each of the two that it has worked, for all reads of the hub and as long as that is open. A token for the live hub counts for neither ([decision 0087](../decisions/0087-when-a-file-read-is-refused-and-how-long-a-success-counts.md)).
- **In Rust, the credential has to be made for the storage account's tenant,** since Spruit does not sign in again when storage names another tenant ([decision 0124](../decisions/0124-when-storage-refuses-a-token-or-a-token-has-run-out.md)).
- **An operator hears of it:** a warning for each partition 30 seconds after a first failed try, if the trouble lasts, and an entry when its requests work again ([Telemetry](telemetry.md#log-events)).
- **If the header `Content-Length` of an answer is invalid and there is no `Transfer-Encoding`,** the answer counts as broken off, and Spruit can try again. That goes before everything else that the answer says: its status, so also "not found", its content and its ETag. It holds for a page of the list of files and for a part of a file ([decision 0127](../decisions/0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md), [ITEM-24](../../spec/stream-items.md#requests-to-storage)).
- **If an answer says success and Spruit can't read it as a whole page of the list of files,** such as a proxy's page, the request fails at once. The strategy hears that it was answered. The error says that somebody has to act, and such an answer never counts as an empty list ([decision 0104](../decisions/0104-rare-moments-of-a-storage-request.md)). An answer that visibly breaks off is tried again, as before.
- **If storage answers a request for a part of a file with something else,** and says success, the request fails at once too. That is so for the whole file, for any other status than 206, for another range, for more bytes than the answer names, and if the ETag is missing or has an unusual form, such as a weak one. The error says that somebody has to act. It names no place where a new read can start, since the file itself can be sound. A program can go on from its last checkpoint. If the answer has another ETag in the usual form, the file has changed, and that error goes first ([decision 0111](../decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md), [decision 0127](../decisions/0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md)).
- **A list of files that goes round in a circle, or brings more than 10 million files of a partition,** ends the read with an error that says that somebody has to act. So does a list that leads back to a page which Spruit has read already, and then ends. In the first 100,000 pages, Spruit always notices that. After them, it still finds each circle that stays the same, but a page can come again unnoticed if storage changes its answers ([decision 0135](../decisions/0135-how-far-spruit-goes-to-notice-a-list-of-files-that-goes-back.md)). A file counts each time that the list has it. So if a partition has more than 10 million files, they can't be read from the first one on. A second bound, of 200 million digits, is for very long numbers at the end of the names; Capture's own come nowhere near it. A third, of 400 million characters, is for all ETags of the list together ([decision 0130](../decisions/0130-more-exact-rules-for-reading-files-from-storage.md)). A list with very many other files is no error, but takes long: the log says after each thousand pages in a row without a file of the partition that Spruit is still listing.
- **A proxy that answers 403 or 407 ends the request at once,** if the HTTP client says so. Any other tunnel that fails counts as `NoConnection`, and a silent proxy as `NoAnswer`. Finding the proxy's name does not count as finding the storage account's ([decision 0101](../decisions/0101-how-spruit-connects.md)).
- **The live hub has a limit of its own** ([below](#when-the-connection-to-the-hub-breaks)).

#### Other waits between the tries

A program can choose other waits between the tries, or hold requests back while storage is down ([decision 0086](../decisions/0086-a-program-can-bring-its-own-retry-strategy.md)). It gives a strategy where the hub is made, and not in the settings, which stay plain data ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)). The names are those of [decision 0094](../decisions/0094-names-for-retries-and-the-waits-that-spruit-brings-along.md), which lists them in its tables.

Spruit brings along one strategy, `Backoff`. It can follow the Fibonacci numbers, here times 0.2 seconds, with a ceiling of at most 20:

```csharp
var retry = Backoff.Fibonacci(unit: TimeSpan.FromSeconds(0.2), longest: TimeSpan.FromSeconds(20));

await using var hub = new EventHub(settings, credential, storageRetry: retry);
```

```rust
let retry = Backoff::fibonacci(Duration::from_millis(200), Duration::from_secs(20));

let hub = EventHub::new(settings, credential)?.storage_retry(retry);
```

`Backoff.Exponential` doubles its values, and is the default with 1 and 30 seconds. `Backoff.From`, or `Backoff::from_fn` in Rust, takes them from a function of the program's own. This one gives a ceiling of 2 seconds for a listing, and of 10 for all else:

```csharp
var byKind = Backoff.From(next => TimeSpan.FromSeconds(next.Kind == RequestKind.ListFiles ? 2 : 10), longest: TimeSpan.FromSeconds(30));
```

- **For all three, the value is a ceiling,** and never more than `longest`. Spruit waits a random time between half of it and the whole. Before the first try it does not wait, and does not call the function. A longer wait that storage asks for goes first, also beyond `longest`, and the rules near the limit hold as above.
- **A value of zero is allowed, and then Spruit does not wait** unless storage asks for it. While storage fails at once in a way that allows another try, many tries can follow each other until the limit is over, or without an end if the program has set none. In .NET, a time below zero is refused when the `Backoff` is made; one that the function gives counts as zero.
- **`Backoff` cannot be derived from.** For more than a function can do, a program writes a strategy: a class with the interface `IRetryStrategy`, or in Rust the trait `RetryStrategy`, which closures implement too. It can pass calls on to a `Backoff`, and then passes on all three methods.

For a strategy of the program's own, these rules hold:

- **Spruit asks before every try, the first one too.** So a strategy that only spaces retries answers zero when no try has failed. `null`, or `None` in Rust, gives up: the request fails at once, and if the read needs it, the read normally ends. To hold a request back for a while, a strategy says no in `MaySend`. All methods have to return promptly, since Spruit cannot interrupt them. In .NET, a method that throws ends the read with its error, if the read needs the request. In Rust, a panic in `wait_before` or `may_send` comes out in the program's next call to the stream. If the call was for a token that several requests wait for, one of their streams passes on the panic, and the others fail with "no token" ([decision 0093](../decisions/0093-more-exact-rules-for-waiting-and-trying-again.md)). One search is an exception, in both languages: after a file that cannot be used, Spruit looks for a number at which a new read can start. If a failure of the strategy, a lack of memory or a mistake in Spruit itself ends that search, the program gets the file's error, without such a number. In Rust, that holds only if the panic or the lack of memory leaves the process running ([decision 0130](../decisions/0130-more-exact-rules-for-reading-files-from-storage.md), [decision 0137](../decisions/0137-when-memory-runs-out-or-spruit-makes-a-mistake.md)).
- **What counts if `Ended` fails** depends on what came before it. In Rust, `ended` must not panic. If `Ended` fails while the request is ending because of the limit, a cancellation, a failure that is not tried again, a token that could not be renewed or, in .NET, a mistake in Spruit itself, that first cause counts, unless `Ended` has run out of memory in .NET ([decision 0130](../decisions/0130-more-exact-rules-for-reading-files-from-storage.md), [decision 0137](../decisions/0137-when-memory-runs-out-or-spruit-makes-a-mistake.md)). If the program does not get the failure of `Ended`, it shows in the log, in .NET with the type of the exception, and in a count in Spruit's metrics ([decision 0132](../decisions/0132-when-a-fault-stops-the-fetch-of-a-token.md), [decision 0099](../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md), [decision 0104](../decisions/0104-rare-moments-of-a-storage-request.md)). The next three cases hold only if nothing else had ended the request, or the fetch of the token, before Spruit called `Ended`. After a failure that allows another try, Spruit looks at the limit before it calls `Ended`, and at a cancellation only after it. So an exception of `Ended` goes before such a cancellation. If `Ended` throws when it hears that a try was answered, the exception comes out, and the answer is not used. If `Ended` fails when a token has come that several requests wait for, each of them gets the same exception in .NET. In Rust, one of their streams passes on the panic, and the others fail with "no token". That token is not used, and the next request that needs a new one fetches it. In Rust, Spruit catches the panic where a first cause counts, but a program built to abort on a panic ends in every case. In Rust, the requests and `ended` also need a runtime that keeps running: a program that blocks its only thread stops both.
- **For every wait that the strategy grants, also one of zero, Spruit calls `Ended` once** to tell it how the try ended. A strategy need not write this method, but a circuit breaker needs it. "Not found" counts as an answer, since storage is alive.
- **After the wait, Spruit asks `MaySend`, or `may_send` in Rust,** if the request has not ended meanwhile ([decision 0090](../decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md)). If the strategy says no, nothing goes out. Spruit asks `WaitBefore` again after 100 milliseconds ([decision 0099](../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md)), but only if the request is still active then: its limit is not over, and the program has not cancelled. So a circuit breaker can choose one request here, let it through and hold the others back until that one has ended. It knows its `Ended` by the number of the request and the count of failed tries together. Nobody has to write the method: without it, the answer is yes.
- **Spruit tells the strategy how much time is left,** or that there is no limit, **what the request is for, and why the last try failed.** A request lists files, reads a file or gets a token. Asking for a file's properties counts as reading a file. If that failure was `Busy` or `ServerError`, the strategy gets the HTTP status too, such as 503. `Ended` gets the same values as the question before it, and its `TryResult` says how the try ended ([decision 0094](../decisions/0094-names-for-retries-and-the-waits-that-spruit-brings-along.md)). A strategy can pass all calls on to another one for one kind, and use Spruit's default for the rest.
- **Requests of a hub that need a token before they are sent share one fetch.** The strategy sees it as one request, and the time left that it is told is the longest that any of them has. A wait that is too long for one of them fails only that one, and not even that one if Spruit holds a valid token just then and the request still has time left ([decision 0093](../decisions/0093-more-exact-rules-for-waiting-and-trying-again.md), [decision 0144](../decisions/0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md)). In rare moments, the result that the strategy hears for such a fetch can be wrong. For example, it can hear `Failed` although the token came just in time. So a strategy that counts results can count one wrongly ([decision 0129](../decisions/0129-exceptions-for-rare-moments-of-a-shared-token.md)).
- **While an old token is still valid, a strategy can't stop a request by holding back the attempt to get a new one.** If it gives up, asks for a wait of more than zero, or says no in `MaySend`, the request uses a valid token if Spruit holds one as the request goes on, as a rule the old one. It waits neither as long as the strategy asked nor for the 100 milliseconds. A wait that was granted ends as `Abandoned`. In that case, and also if the attempt brings no new token, .NET goes on as soon as `Ended` has returned. So an `Ended` that hangs holds up the requests that wait for the attempt. In Rust, they go on at once, if the program's runtime has a thread free ([decision 0107](../decisions/0107-when-spruit-fetches-a-new-token-for-storage.md), [decision 0133](../decisions/0133-more-rare-moments-of-a-token.md), [decision 0144](../decisions/0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md)).
- **The limit above holds for every strategy,** and Spruit decides which failures allow another try.
- **One object serves all partitions of a hub, from several threads at once.** Another hub can have another one. For reading live there is a second one, `liveRetry` ([below](#when-the-connection-to-the-hub-breaks)).
- **Spruit reports every retry itself,** whatever the strategy is ([Telemetry](telemetry.md)).
- **A retry policy for the Azure SDK can be used through a bridge** ([decision 0088](../decisions/0088-retry-policies-of-the-azure-sdk-can-be-plugged-in.md)). For storage, `AzureRetry.From(…)` in .NET takes a `DelayStrategy` and the greatest number of retries, or the `RetryOptions` of a client, and `AzureRetry::from(…)` in Rust takes an `Arc<P>`, where `P` implements `azure_core`'s `RetryPolicy`. For the live hub in .NET it is an `EventHubsRetryPolicy`, with a package of its own that comes with the live reader. In .NET, Azure.Core's class `RetryPolicy` cannot be used. If a client has one set, it ignores its own `Retry` settings, and a bridge from those gives Spruit settings that are not in use. A policy behind a bridge is asked only after a failure, so a circuit breaker needs Spruit's own interface.

### When the connection to the hub breaks

> **Status of this section:** design. [decision 0110](../decisions/0110-when-a-live-reads-connection-to-the-hub-breaks.md) has the rules, and [ITEM-25](../../spec/stream-items.md#the-connection-to-the-hub) their exact form.

If the connection of a live read breaks, Spruit opens the hub again at the last event that it gave out, and checks that the hub still has it. Before its first event, it normally opens the hub at its start again. Decisions [0171](../decisions/0171-where-the-hub-is-opened-again-behind-an-unreadable-event.md) and [0189](../decisions/0189-an-unreadable-event-can-be-the-place-of-a-read.md) have the other cases. A short break costs a program nothing but time. Spruit tries for five minutes by default, and waits between tries as for storage. A program can set another time, or say that it wants no limit:

```csharp
HubTimeout = TimeSpan.FromMinutes(10),   // Timeout.InfiniteTimeSpan for no limit
```

```rust
.hub_timeout(Some(Duration::from_secs(600)))?   // None for no limit
```

- **The time runs while the read needs the hub and has no open receiver, and once it has opened the hub again after a break or a silence, until it has found its place there** ([decision 0174](../decisions/0174-the-limit-for-the-hub-runs-until-the-place-is-proven.md)). An open receiver alone doesn't stop it then. A limit that is shorter than the [answer time](#the-readers-set-times) can therefore end a sound read on a quiet partition. At a start, the time stops as soon as the receiver is open. A retry strategy can give up earlier. Apart from that, waiting for the next event has no limit, but a connection on which no byte comes for two minutes counts as broken. After a break, the next one has the full time again once a new event has come, or once the receiver has been open for 30 seconds and the read has found its place. So a connection that breaks again and again, each time after more than that, never ends a read.
- **Some failures end the read at once:** a right that is missing, a token that the hub refuses at an opening although it is new, a hub, partition or consumer group that doesn't exist, or another reader that has taken over the partition. So does an answer that breaks the protocol or one of Spruit's limits, and a mistake in Spruit itself that ends an opening which the read needs ([decision 0132](../decisions/0132-when-a-fault-stops-the-fetch-of-a-token.md)). So does a failure of the program's own retry strategy, even in a check that the read doesn't need. In .NET, that holds too if the strategy's failure ends the fetch of a token that an opening waits for. If it is settled already that no token will come and what each opening will do next, a failure of `Ended` changes nothing. A lack of memory while fetching the token or handing it to the hub ends the read (decisions [0132](../decisions/0132-when-a-fault-stops-the-fetch-of-a-token.md) and [0187](../decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)). In a run with a coordinator, an assignment that has a new owner ends alone. If a hub has never had a token, or its name has never been found, that ends the read at once too. After every other failure, Spruit tries again. It also does so if the token that the hub refuses had already run out by the machine's clock when Spruit handed it over, but only once each time that the read needs a receiver ([decision 0133](../decisions/0133-more-rare-moments-of-a-token.md)). A program that is one reader too many in its consumer group therefore gets its error only once the time is up, by default after five minutes. The log warns after 30 seconds.
- **After 30 seconds without an open receiver, the files help out,** in a read that may use them and if they hold the last event and a later one. A mode change says so (`live-unavailable`). The change itself brings no gap item. Events then come as late as Capture writes them. If the files don't hold the last event, Spruit keeps trying the hub, and doesn't go on in the files with a gap.
- **With the hub away, a quiet partition can end a read too.** Spruit can't tell it from a Capture that has stalled. The read then ends once no file has come for the [silence time of the files](#the-readers-set-times), and the hub hasn't come back in the time after that, by default five minutes.
- **Spruit renews the hub's token five minutes before it runs out.** If that fails, or if the new token has less than five minutes left, it goes on reading for as long as the hub allows it, and normally tries again 30 seconds after the end of the attempt ([decision 0129](../decisions/0129-exceptions-for-rare-moments-of-a-shared-token.md)). If a token came, the 30 seconds count from when Spruit got it, unless Spruit then handed it over and no connection took it ([decision 0133](../decisions/0133-more-rare-moments-of-a-token.md)). If no new token could be used, the log is to say so once, until a renewal works ([Telemetry](telemetry.md#log-events)). So a read can bring events for some minutes after its token has run out. There are two exceptions. In .NET, a lack of memory during the renewal ends every read of this hub that has an open receiver. And if a mistake in Spruit itself stops the renewal, it begins again when a read of this hub next opens a receiver ([decision 0132](../decisions/0132-when-a-fault-stops-the-fetch-of-a-token.md)).
- **`Start.FromNow` needs the hub's answer which event is the newest,** unless the read uses files only. For now Spruit asks over HTTPS alone, so a program that can't reach the hub that way can't start there. If the answer doesn't come within the [answer time](#the-readers-set-times), the read ends with an error. If the connection breaks before the first event, the place of a start doesn't move once Spruit knows the event of the start.
- **The hub's retry strategy is `liveRetry`,** in Rust `live_retry`. By default it is the same as for storage. It hears of an opening as `RequestKind.OpenReceiver`. Two failures are new: `RetryFailure.TooManyReaders`, and `RetryFailure.Unknown` for a reason that Spruit doesn't know. Rust has the same names, with `::`. `HttpStatus` and `RequestedWait` are always empty here. The first time in a request that a try fails because the hub refuses a token which had already run out, the strategy hears `Failed`, and `NoToken` if Spruit asks it about the next try ([decision 0133](../decisions/0133-more-rare-moments-of-a-token.md)). `Answered` comes once the connection is repaired, so on a quiet hub no earlier than 30 seconds after the receiver has opened, or if the hub has given an answer after which there is no other try. A circuit breaker that lets one read try first holds the others back for that long.

### How Spruit connects

Most programs set nothing here. By default, Spruit speaks AMQP over TCP on port 5671, and HTTPS on port 443. It follows the environment variables for a proxy. Three settings change that ([decision 0101](../decisions/0101-how-spruit-connects.md)). They are designed and not built:

```csharp
UseWebSockets = true,                                         // AMQP on port 443
Proxy = Proxy.At(new Uri("http://proxy.example.com:8080")),   // Proxy.None for none
ConnectTo = "hub-gateway.example.com",                        // in the place of the namespace's host
```

```rust
.use_web_sockets(true)
.proxy(Proxy::at("http://proxy.example.com:8080")?)
.connect_to("hub-gateway.example.com")?
```

- **AMQP over TCP never goes through a proxy.** To send AMQP through one, set `UseWebSockets` too. Storage and questions over HTTPS need no such setting. If a connection over TCP cannot be made, the error names that setting. Spruit never changes over by itself.
- **The credential fetches its tokens itself.** Spruit cannot tell it to use the proxy, so a program that sets only `Proxy` here can fail at the first token.
- **`Proxy.FromEnvironment` is the default,** and is read once, when the hub is opened. It takes the first of `https_proxy`, `HTTPS_PROXY`, `all_proxy` and `ALL_PROXY` that is not empty. The first of `no_proxy` and `NO_PROXY` that is not empty lists the hosts to leave out. A name there stands for that host and all hosts below it, in both languages. Spruit compares the list with the host that it connects to: that of storage, or `ConnectTo`, or else the namespace's. A proxy that is set only in Windows or macOS is not used.
- **In the list, an entry is a name, an IP address or `*`** ([decision 0109](../decisions/0109-how-spruit-reads-the-address-of-a-proxy.md)). Spruit passes over anything else, and looks at the other entries. If none of them matches the host, it goes through the proxy, if one is set. Among the entries that it passes over are a range of addresses like `10.0.0.0/8`, which curl takes, one with a port, and a short form of an address like `10.1`.
- **`Proxy.None` and `Proxy.At` don't read the environment.** In the setting, the proxy's address begins with `http://`. In a variable, it need not: `proxy.example.com:8080` is enough. Without a port, it is 80. So a word such as `off` in a variable counts as the name of a proxy.
- **A proxy that asks for a password is not supported yet.** `Proxy.At` refuses an address with a user name or password. If the variable holds one, or any other address that Spruit refuses, opening the hub fails, but only if Spruit would need that proxy.
- **With `ConnectTo`, the certificate still has to be valid for the namespace's name.** This is meant for a gateway that passes the encrypted bytes on, and so sees neither the token nor the events. One with only a certificate for its own name is refused. The setting holds for AMQP and for questions over HTTPS, on the usual ports. A [private endpoint](https://learn.microsoft.com/azure/event-hubs/private-link-service) needs no `ConnectTo`, but whoever looks up the namespace's name, Spruit or the proxy, has to be given its private address.
- **Hubs of one namespace share an AMQP connection** if they were given the same object as their first credential, and if both connect over TCP or both over WebSockets, to the same host and port, and through the same proxy or none. What counts is what each found when it was opened. In Rust, the reads also have to run in the same runtime when they look for a connection ([decision 0138](../decisions/0138-when-a-shared-connection-to-a-hub-closes.md)).
- **No setting turns the check of certificates off.** Spruit trusts what the machine trusts. To check a certificate, it asks no other host: it fetches none that the server has left out, and does not ask whether one has been withdrawn
  ([decision 0106](../decisions/0106-what-spruit-asks-other-hosts-while-it-checks-a-certificate.md)). If a server or proxy leaves out one that is needed and the machine doesn't have it, the connection is refused until it is installed on the machine. In Rust on Windows, the system can still fetch a missing certificate for storage ([decision 0114](../decisions/0114-certificates-in-rust-on-windows.md)). On macOS, we haven't been able to confirm that nothing is fetched ([decision 0115](../decisions/0115-certificates-on-macos.md)).

### The consumer group

A consumer group belongs to the hub. A receiver on the hub is always in one, and in each group the hub limits how many can read a partition at once ([Platform facts](platform-facts.md#verified-facts)). [Decision 0052](../decisions/0052-the-consumer-group-of-a-live-read.md) has the rules:

- **Only a live read uses it,** and a start at an offset, which the reader first looks for in the hub, unless it reads files only. Reading files does not. But if a read of files only asks the hub (`askHub`), the request names the group that the program has set, or `$Default`. It joins none, and takes no place in it ([decision 0077](../decisions/0077-how-the-reader-asks-the-hub.md)).
- **A program without a coordinator can leave it out,** as every example on this page without a coordinator could, the one that merges partitions too. It then reads in `$Default`, which every hub has. Its reader is never exclusive, so it disconnects nobody.
- **`$Default` is shared.** In one group, a partition has room for five such readers. An exclusive reader there, such as Microsoft's Event Processor, keeps them all out. That may show only when the read goes live, long after the program started. So give a program that keeps running a group of its own.
- **Two copies of such a program do not share the work.** Each reads the events for itself. To divide partitions among instances, use a [coordinator](coordination.md).
- **A program with a coordinator has to name the group,** for each hub that it does not read as files only, or Spruit refuses to start. Its reader is exclusive: it can disconnect other readers of its partitions in that group. The program may name `$Default`, if that is what it wants. All its instances use the same group.
- **Spruit creates no consumer group.** The one that a program names has to exist.

**Which reads never need to set one?** (A program that has the right for one group alone may have to, if it lets the reader ask the hub.) A read of [files only](#which-source-a-read-uses), also with a coordinator, and every read of [one Capture file](#read-a-file-that-is-in-memory) by itself. A program that reads files first and accepts a long lag normally reads files alone, but if Capture stalls, the reader tries to go live.

## Read a file that is in memory

For a Capture file on a local disk, a program gives the path, and Spruit decodes one block at a time. That call is near the end of this section. A tool, a test, or a function that a storage event starts can also have the file's bytes already, for example from a download. For those the Event Hubs package is to have two ways ([decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)). The plain call exists. The asynchronous read, which comes first here, is planned.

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
    await HandleItemsAsync(CaptureFile.ReadItemsAsync(bytes, cancellationToken));
}
else
{
    await HandleItemsAsync(partition.ReadItemsAsync(Start.EarliestAvailable, cancellationToken));
}
```

```rust
async fn handle_items(items: impl Stream<Item = Result<StreamItem<EventHubsEvent>, ReadError>>) -> Result<(), ReadError> {
    let mut items = std::pin::pin!(items);
    while let Some(item) = items.try_next().await? {
        handle_item(item);
    }
    Ok(())
}

if from_file {
    handle_items(CaptureFile::read_items(&bytes)).await?;
} else {
    handle_items(partition.read_items(Start::EarliestAvailable)).await?;
}
```

What the file's stream promises is less than a partition's:

- **It cannot be the source of a plan.** It has no start to choose, and no read can resume from its checkpoints.
- **It ends when the file does,** without an error, and the program goes on after the loop. A partition's stream does that only if the program asks for [an end](#end-when-caught-up).
- **A read that succeeds gives event batches only.** That there is no gap says nothing about what is missing: one file cannot show whether there are events before it or after it.
- **Its checkpoints cannot resume a partition.** A checkpoint says what kind of read it came from, also when it is stored, and a partition's read refuses a file's with an error. Accepted, it could pass over events in silence. So a handler that saves
  checkpoints needs another place for a file's, or leaves the saving out: one saved over a partition's can cost the last place to resume from.
- **Its merge times** count from the file's first event, so they can be earlier than a partition's for the same events.
- **It takes one whole file.** Several files, other starts and groups wait for [#112](https://github.com/pcshrosbree/spruit/issues/112).

**With a plain call,** for code that only wants the events ([decision 0074](../decisions/0074-the-plain-read-of-a-file-in-memory.md)). It is a loop. If the file has a fault, the good events before it come out first, and then the loop ends with the error:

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

- **In these examples, Rust gives the file's blocks and .NET its events,** for the reason that holds for batches: a .NET event owns its memory, and a Rust event is a view into the block that does.
- **The error is the public one for a refused Capture file** ([decision 0043](../decisions/0043-the-public-error-for-a-refused-capture-file.md)): `CaptureFormatException` in .NET, `CaptureFormatError` in Rust, where it is a case of `ReadError`. The other cases there are `OutOfMemory` and `Io`. A read from a local disk can give `Io`, and the planned read from a `std::io::Read` will use the same case. For an event that cannot be used it gets three more kinds: `SequenceNumberNotRising`, `EnqueuedTimeUnusable` and `OffsetUnusable`. It also gives the sequence number of the last event that came out, if there was one.
- **Collecting the whole file at once loses the good events of a bad one.** In .NET, `ToList()` throws at the fault, and the events that it had are lost with the list. So are those that a Rust program collects into one `Result`. A program that wants them uses the loop.
- **A damaged header shows itself** at the first step of the loop in .NET, and at `open` in Rust. A second loop over the same result in .NET decodes the file again.
- **A block in Rust can be the good first part of a stored one,** if an event in it cannot be used. The error is then the next item.

**For both ways:**

- **They are to take options too,** not shown here: the decoder's limits, and whether an event has its offset.
- **They give the reader's events,** with the same values and the same checks. A fault ends the read with an error, after the good events before it. A block that cannot be decoded gives nothing ([decision 0041](../decisions/0041-nothing-of-a-faulty-block-is-delivered.md)). If a block was decoded and one of its events cannot be used, the good events before that one still come ([decision 0069](../decisions/0069-the-good-events-before-a-bad-one-are-delivered.md)). The fault gives no gap item
  ([decision 0070](../decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)). One fault they cannot see: a file that was cut off exactly between two
  blocks looks whole, unless the program knows how long it should be.
- **Decoding keeps the thread busy,** in the asynchronous read too: nothing in it waits. A block is decoded in one go, without a stop. The asynchronous read in .NET looks at a cancellation before each batch, and in Rust the program can drop the stream.
  In Rust the stream need not give way to other tasks between batches. For a large file, open it and go through its blocks inside tokio's `spawn_blocking`.
- **The boundary for another decoder stays internal** ([decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).

**A file on a local disk has a plain call too** ([decision 0080](../decisions/0080-a-capture-file-is-read-from-a-local-disk.md)). The program gives its path, and Spruit decodes one block of the file at a time. The decision has the rules for errors. Those under [A file that cannot be read](#a-file-that-cannot-be-read) are for files in storage: an ordinary I/O error of the disk need not name a place in the file, and does not name the last event. The call is `CaptureFile.ReadEventsFromFile(path)` in .NET and `LocalCaptureFile::open(path)?.blocks()` in Rust. In .NET, `CaptureFile.ReadEventsFromFileAsync(path)` gives the same events and errors about the file, and keeps the program's thread free while it waits for the disk. Each of its loops has a thread of its own for that.

**More ways are to come** ([decision 0082](../decisions/0082-more-ways-to-read-one-capture-file.md)): in .NET a plain and an asynchronous call for an open `System.IO.Stream`; in Rust a plain call for anything that implements `std::io::Read`. Such a stream only has to go forward, so an entry of a zip archive can be read as it is. It has to end where the file ends. None of them is built yet.

**The asynchronous calls have a limit** ([decision 0085](../decisions/0085-how-long-spruit-waits-for-storage.md)): five minutes for each step, so for opening, for checking, for each read, and for a path also for closing and for the look at the length below. `ReadEventsFromFileAsync(path, timeout, cancellationToken)` and `ReadEventsFromStreamAsync(stream, timeout, cancellationToken)` take another time, longer than zero and up to about 49 days, or none with `Timeout.InfiniteTimeSpan`. When it is over for any step but closing, the loop ends with a `TimeoutException`, which names the step, the limit, and the file if its name can be shown. For a path it ends at once. If the block that the reader is working on has fully arrived, the events that are due from it come first. For a stream, a fault in that block is then the only error.

- **A step that hangs,** on a network drive for example, can go on behind the loop, also after the program has cancelled. While 16 or more loops that have ended still have a step that hangs, closing the file included, a new loop over a path fails with a `TooManyPendingReadsException`, a kind of `IOException`, when it is asked for its first item, before it opens the file ([decision 0087](../decisions/0087-when-a-file-read-is-refused-and-how-long-a-success-counts.md)). If the program has cancelled already, the loop ends with that instead.
- **Before Spruit reports a fault in a file that it reads by its path, it looks at the file's length again,** since the file could have changed. The good events come out before that. If the length is another one, or cannot be had, the loop ends with an I/O error instead of the fault. If the program cancels, or the limit runs out, before the answer is there, the loop ends with that, and the program does not hear of the fault ([decision 0093](../decisions/0093-more-exact-rules-for-waiting-and-trying-again.md)).
- **Each loop over a path has a thread of its own,** so 200 files that are read side by side take 200 threads.
- **At its end, such a loop waits until the file is closed,** also after a fault or if the program leaves it early. If closing worked, the program can then delete or move the file. The loop does not wait after a cancellation, or if another step took too long. If the program cancels during the closing, only the wait ends: the loop ends normally, or with the error that it had already. If closing fails or takes longer than the limit, that is no error, and the file may still be open ([decision 0093](../decisions/0093-more-exact-rules-for-waiting-and-trying-again.md), [decision 0090](../decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md)).
- **For a stream of the program's own,** the loop waits until the stream returns, so a stream that does not listen to the token can hold it.

Nothing can stop a plain call.

**Spruit has no plain call that fetches from a hub or from storage itself.** It would have to block a thread while it waits. A program that can afford that has the means already: `ToBlockingEnumerable()` in .NET, or a tokio runtime's
`block_on` in Rust. Neither belongs inside asynchronous code, where blocking can hang or panic.

## Read an event's number

A sender can give each event an identifier and a number of its own, in [this format](../../spec/envelopes.md). The package for that works with the events of any library, and to read them it needs no other package: the program hands it a function that looks up a property by its name. Reading exists in both languages. In .NET it is `Spruit.Envelopes`. [Its README](../../dotnet/src/Spruit.Envelopes/README.md) has a whole program with that function, here called `Find`:

```csharp
Envelope envelope = Envelope.Read(found, found.Fields.ContentType, Find);

if (envelope.TryGetNumbered(out NumberedEvent numbered))
{
    Console.WriteLine($"number {numbered.Number} of run {numbered.Run}");
}
```

In Rust it is the crate `spruit-envelopes`. There, `Envelope` is an enum. A program uses `if let` for numbered events alone, as here, or `match` for all four results. [Its README](../../rust/crates/spruit-envelopes/README.md) has a whole program too, whose function is called `look_up`:

```rust
if let Envelope::Numbered(numbered) = read(event.fields().content_type(), |name| look_up(&event, name)) {
    println!("number {} of run {}", numbered.number(), numbered.run());
}
```

**All of these names exist, in both languages.** Like all others, they can change until the first release.

| What it names | .NET | Rust |
| --- | --- | --- |
| The read, and its result | `Envelope.Read`, `Envelope` | `spruit_envelopes::read`, `Envelope` |
| An event with a number whose check value fits | `TryGetNumbered`, `NumberedEvent` | `Envelope::Numbered` |
| A CloudEvent without such a number | `TryGetOtherCloudEvent` | `Envelope::OtherCloudEvent` |
| An event whose envelope can't be trusted, and why | `TryGetFailure`, `EnvelopeFailure` | `Envelope::Failed`, `EnvelopeFailure` |
| Every other event | None of the three calls returns true | `Envelope::Ordinary` |
| Type, source and id together | `CloudEventFields` | `CloudEventFields` |
| The number in its run, and the run's name | `Number`, `RunName` | `number`, `RunName` |
| What the program's function gives, and the function's type | `EnvelopeProperty`, `PropertyFinder` | `Property`, and a closure |
| The lookup on Spruit's own event, and its answer | `FindProperty`, `PropertyPresence` | `find_property`, `FoundProperty` |

The names for sending with Spruit itself come here with the code that sends.

## Number the events that you send

A program that sends with a client of its own can let `Spruit.Envelopes` or `spruit-envelopes` number its events. The program hands over two functions: one adds an event to its client's batch, and one sends that batch. The READMEs [for .NET](../../dotnet/src/Spruit.Envelopes/README.md#number-your-events) and [for Rust](../../rust/crates/spruit-envelopes/README.md#number-your-events) have the steps, and [the page on counting](../../spec/counting.md) the rules.

In Rust, all of this stands behind the Cargo feature `numbering`. It is on by default, and brings one dependency, for the random name of a run ([decision 0167](../decisions/0167-where-rust-takes-the-name-of-a-run.md)).

| What it names | .NET | Rust |
| --- | --- | --- |
| The object that counts for one partition, and one batch of it | `EventNumbering`, `BeginBatch`, `NumberedBatch` | `EventNumbering`, `begin_batch`, `NumberedBatch` |
| A new run that gets no name | .NET's own exception | `RunNameError` |
| What the program says of an event | `EnvelopeDetails` | `EnvelopeDetails` |
| To give an event its number, and the properties to set | `TryAdd`, `EnvelopeTaker`, `WrittenEnvelope` | `add` with a closure, `Added`, `WrittenEnvelope` |
| An event that can't get a number, and why | `EnvelopeRefusedException`, `RefusalReason` | `EnvelopeRefusal`, `RefusalReason` |
| To send, and what became of it (decisions [0158](../decisions/0158-how-a-send-in-dotnet-tells-what-became-of-its-events.md) and [0168](../decisions/0168-how-a-send-in-rust-tells-what-became-of-its-events.md)) | `SendAsync`, `SendOutcome`, `SendOutcomeUnknownException` | `send`, `SendOutcome`, `NotKnown` |
| To end a run, and the event for it | `EndRunAsync`, `ClosingEvent` | `end_run`, `EndRunError`, `ClosingEvent` |

These names, too, can change until the first release.

## Several workers

**Inside, the reader joins its stages with bounded channels** ([decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)): those that fetch, decode and deliver. In .NET that is `System.Threading.Channels`, part of the runtime, and in Rust `tokio::sync::mpsc`. In both,
a writer that awaits its write waits while the channel is full. .NET's channel does so in its default mode; its other modes drop items, which invariant 13 forbids.

**A channel's capacity is not enough by itself.** It counts items and not bytes, and one batch can be far larger than another. The memory that a group reads ahead has one budget in
bytes, which counts all the memory of every batch it keeps, and every copy. And whenever a request of the program would otherwise have to wait, there must be room for the next item, or the end, of each partition that has not ended and of which the group holds no event. Otherwise
a full buffer elsewhere could stop the group for good ([MERGE-20](../../spec/merge.md#stall-policy)).

**The API has no channel,** in either language. It would be a second way to read, whose cancellation, queued items and failures Spruit would have to specify. A program that needs a queue puts its own channel behind the loop, and
then also has to stop what fills it: in .NET, abandoning a `ChannelReader` does not tell the producer. The most common reason for a queue, several workers, needs none:

```csharp
await Parallel.ForEachAsync(
    partition.ReadBatchesAsync(start, Gaps.Stop, cancellationToken),
    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
    async (batch, stop) => await HandleInAnyOrderAsync(batch, stop));
```

```rust
partition
    .read_batches(start, gaps::stop)
    .try_for_each_concurrent(8, |batch| async move { handle_in_any_order(batch).await })
    .await?;
```

The Rust one runs up to eight handlers at a time inside one task: they take turns, and do not run on several threads.

**Both are only for work that may finish in any order.** A rule for gaps that goes on can then run before the batch in front of the gap is done. After an error, .NET asks the running handlers to stop and waits for them,
and Rust drops them where they are. In Rust the handler's error has to be the stream's error type, or be mapped to it. A program that needs the order keeps the plain loop.

**Whenever a program hands items on,** to workers or to a queue:

- **Handing an item on is not handling it.** Save a checkpoint only when the work at the far end is done, for that batch and everything before it.
- **Limit how many batches may be done ahead of the saved checkpoint.** One slow batch holds the checkpoint back while the other workers go on. After a crash, all that work may have to be done again.
- **With pooled batches,** the duty to give a batch back passes to whoever accepts it. Each batch is given back exactly once, also one that was refused, or accepted and never handled. The examples use the default form,
  which has no such duty.

A sample that feeds TPL Dataflow may come later.

## The F# package

`Spruit.FSharp` has functions with the source last, and gives results as values ([decision 0049](../decisions/0049-errors-in-the-fsharp-package.md)):

```fsharp
let readAll (partition: EventHubPartition) cancellationToken =
    task {
        let! outcome =
            partition
            |> Partition.readBatches Start.EarliestAvailable Gaps.stop
            |> Read.run handleThenGoOn cancellationToken

        match outcome with
        | Ok() -> return 0
        | Error failure ->
            report failure
            return 1
    }
```

```fsharp
let runOrders (hub: EventHub) store cancellationToken =
    let plan =
        { Source = hub |> EventHub.partition "0"
          FirstStart = Start.EarliestAvailable
          OnGap = Gaps.stop
          Progress = Progress.inStore store
          Until = None }

    plan |> ReadPlan.run handleAll cancellationToken
```

- **`Read.run` calls the handler for each batch,** and the handler says whether to go on or to stop. An `Error` holds a failure of the read that the package recognises. A cancellation, an exception of the handler and any other failure come out as exceptions.
- **`ReadPlan.run` is to keep the handler's own `Result`** (*record to come*) and give it back beside the failures of the read and of a save. Which of these are an `Error` is open.
- **The settings and the hub are the same objects as in C#.** The package has functions over them, such as `EventHub.partition`, and `Partition.readBatches` for a partition.
- **`Read.until`** gives a read of files only [its end](#end-when-caught-up).
- **`Read.withWaitLimit`** puts a wait limit on a read. The handler then matches on `Ready batch` or `TimedOut`.
- **The items are a union of the package's own,** which the compiler checks today ([decision 0015](../decisions/0015-fsharp-package-priorities.md)). The computation expression that decision 0015 gives to settings and groups is not sketched here.

## Test a program

Spruit is to ship a testing package for each language, `Spruit.EventHubs.Testing` and `spruit-eventhubs-testing`, and F# functions for the first in `Spruit.FSharp.Testing` ([decision 0060](../decisions/0060-the-testing-packages-and-their-reach.md)). A test states which events a partition holds, how Capture writes its files, and when the program starts. The real reader then runs over that, in memory and on simulated time, and the program uses the settings that it has in production, without a credential. None of it is built. [Testing a program that uses Spruit](testing-programs.md) describes it.

**In .NET, a test can also put something else in the place of the reader** ([decision 0092](../decisions/0092-names-for-opening-a-hub-and-reading-it.md)). A partition and a group implement a small interface, which has the two reads and nothing else:

```csharp
public interface IEventReader<TEvent>
{
    StreamRead<EventBatch<TEvent>> ReadBatchesAsync(Start start, Func<Gap<TEvent>, GapAction> onGap, CancellationToken cancellationToken = default);
    StreamRead<StreamItem<TEvent>> ReadItemsAsync(Start start, CancellationToken cancellationToken = default);
}
```

A class that takes an `IEventReader<EventHubsEvent>` can read either of them, and a test can give it [a stand-in](testing-programs.md#a-stand-in-for-the-reader). The interface is no way to attach another source. It leaves out the starts of `PartitionStart`, because a group cannot take them.

## If you know Microsoft's clients

What the options of Microsoft's own clients for reading become here, as of `Azure.Messaging.EventHubs` 5.12.2 for .NET and `azure_messaging_eventhubs` 0.17.1 for Rust:

| .NET: `ReadEventOptions` and `EventPosition` | Rust: `OpenReceiverOptions` | In Spruit |
| --- | --- | --- |
| `MaximumWaitTime` | `receive_timeout` | [A wait limit](#when-nothing-comes) in .NET, and `timeout` in Rust. Neither ends the read |
| `TrackLastEnqueuedEventProperties` | None | The read tells the number and time of the newest event that the reader last heard of ([above](#when-nothing-comes)) |
| `PrefetchCount`, `PrefetchSizeInBytes`, `CacheEventCount` | `prefetch` | One option, the [read-ahead memory](#options), in bytes. It covers files too |
| `OwnerLevel` | `owner_level` | No option. Only a live receiver has a level. With a coordinator, it is exclusive and the coordinator gives the level. Without one, it never is ([the consumer group](#the-consumer-group)) |
| `EventPosition` | `start_position` | [Where to start](#say-where-to-start). There is no default |

The Event Processor's work, dividing the partitions among copies of a service, is a [plan](#run-a-plan) with a coordinator.

## What waits for a record

The shape of these parts is agreed. Until the record is accepted, today's records and the specification hold.

| Part of this page | What the record has to settle |
| --- | --- |
| [`ReadPlan.run`](#the-f-package) in F# | How it gives back the handler's `Result`, and which failures are a value |
| `HubStart.EarliestInHub` | What it means for files only, and for a group |

## What is still open

- **All names that no record settles,** beside those for [an event's number](#read-an-events-number): those for groups, plans and runs, for the wait limit, for the bridge from a retry policy to the live hub, for the further arguments of `AzureRetry.From`, for the other settings, and for what each item holds, such as the two sides of a gap. [Decision 0092](../decisions/0092-names-for-opening-a-hub-and-reading-it.md) settles those for opening a hub and reading it, [decision 0094](../decisions/0094-names-for-retries-and-the-waits-that-spruit-brings-along.md) those for retries, [decision 0101](../decisions/0101-how-spruit-connects.md) those for how Spruit connects, and [decision 0043](../decisions/0043-the-public-error-for-a-refused-capture-file.md) those of the error for a refused Capture file. Those of the plain read exist. All of them can change until the first release.
- **What the event's type is in a group with several brokers.** Its events share only a position, a time and a body ([EVENT-18](../../spec/event-model.md#the-cores-event)). It waits for the connector interface.
- **How a partition's reads in Rust take both kinds of start,** and when a program has to call `storage_credential`.
- **What a Rust reader promises about its types:** whether it is `Send` and needs no `pin!`, as this page assumes, and the same for batches and checkpoints. `tokio::spawn` requires a `Send + 'static` future. To settle when the Rust reader's public types are written.
- **How a checkpoint is stored,** by a program and by a store. To settle when the reader can first resume.
- **The other public exception types** ([When a read fails](#when-a-read-fails)), among them those for settings that are refused and for a hub that cannot be opened, and how a program sees whether another try is worth it.
- **How a program finds out which partitions a hub has,** and learns of a new one.
- **[An end](#end-when-caught-up) for a read that uses the live hub** ([#144](https://github.com/pcshrosbree/spruit/issues/144)). Decision 0064 has no end at a time, such as "yesterday, and then stop": enqueued times can go backwards, and a quiet partition may never show that the time has passed.
- **The default values of the [set times](#the-readers-set-times),** except that for the silence of the live link; the range and the precision of all of them; and the limit for a list of files ([#28](https://github.com/pcshrosbree/spruit/issues/28)). [Decision 0067](../decisions/0067-the-readers-set-times.md) lists more that is open, such as what the reader does when the hub does not answer in time.
- **How a group's checkpoint is looked at,** partition by partition. It has one place for each.
- **Which source id the events of a file in memory carry.**
- **An option to go past a [file that cannot be read](#a-file-that-cannot-be-read) in the middle of a read,** with a gap item.
- **Whether Spruit can look up where the Capture files are,** so that the program need not say it ([Attaching](reader.md#attaching)).
- **Whether a hub can be opened with a key or a connection string** ([#34](https://github.com/pcshrosbree/spruit/issues/34)).
- **The call that gives a pooled batch back** (decision 0036).
- **Reading a partition from its files with no hub to name,** and what ends such a read ([#112](https://github.com/pcshrosbree/spruit/issues/112)), and reading them from a folder
  ([#119](https://github.com/pcshrosbree/spruit/issues/119)).

**Decided, but to look at again before the batch type is first published: a file's checkpoint.** [Decision 0039](../decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) gives every batch of a file one that a partition refuses. A program with a store of its own can still save it over a
partition's. Without one that could not happen, but then every program that saves checkpoints would have to handle a missing one. After the type is published, changing it breaks programs.
