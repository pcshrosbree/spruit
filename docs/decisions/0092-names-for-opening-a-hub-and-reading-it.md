# 0092. Names for opening a hub and reading it

> *The names with which a program opens a hub and reads its events, in .NET, F# and Rust. A program gives a read its end by calling `.Until(End.CaughtUp)` on it, before the loop starts. In .NET, a small interface with the two reads, `IEventReader<TEvent>`, lets a program replace Spruit in its own tests. Until Spruit can read the live hub, opening a hub whose reads would need it is an error.*

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0060](0060-the-testing-packages-and-their-reach.md), for .NET only: its last alternative, which refuses a stream that a test fills item by item and leaves every item but a batch to a simulation
- **Issue:** [#95](https://github.com/pcshrosbree/spruit/issues/95) and [#144](https://github.com/pcshrosbree/spruit/issues/144), each in part

## Context

The records before this one say how a program opens a hub and reads it. They left the names open, and the [API sketch](../design/api.md) used provisional ones. The code for reading files from storage comes next, and needs names. Three questions belong to them:

- **How a loop asks for an end.** [Decision 0064](0064-a-read-can-end-when-it-has-caught-up.md) lets a read of files only end when it has caught up. It did not say how a program asks for that outside a plan.
- **What a build does that cannot read the live hub yet.** By default, a hub with Capture is read *files first*: when the files run out, the reader waits for the next one or tries to go live. A hub without Capture is only read live. The reader is built part by part, and files come first.
- **How a .NET program replaces Spruit in its own tests.** Decision 0060 gives it a simulation, in which the real reader runs. That is a lot for a test that only wants two events.

Nothing of this is built yet.

## Decision

### The names

1. **These are the names.** They follow [decision 0023](0023-naming-rules-for-the-public-interface.md).

   | What it is | .NET | Rust, where it differs |
   | --- | --- | --- |
   | A hub that a program has opened | `EventHub` | `EventHub::new` gives a `Result` |
   | What to read, as plain data | `EventHubSettings` | `EventHubSettings::new` gives a `Result` |
   | Where the Capture files are, or that there are none | `Files.Capture(address, nameFormat)`, `Files.None` | `Files::capture(address)?`, with `.name_format(format)?` for a format that is not Capture's own; `Files::None` |
   | Which source a read uses | The setting `ReadFrom`: `ReadFrom.FilesFirst(acceptedLag)`, `.LiveFirst(within)`, or `.LiveFirst()` for no limit, `.FilesOnly(askHub)` | The method `read_from`, and an enum: `ReadFrom::FilesFirst { accepted_lag }`, `::LiveFirst { within }` with an `Option`, `::FilesOnly { ask_hub }` |
   | Other settings | `ConsumerGroup`, `StorageTimeout`, `IncludeOffset`, `ResumePastUnreadableFiles` | `consumer_group`, `storage_timeout`, `include_offset`, `resume_past_unreadable_files` |
   | A second credential, for storage alone | The parameter `storageCredential` | The method `storage_credential` |
   | One partition | `hub.Partition("0")`, an `EventHubPartition` | `hub.partition("0")` |
   | A read of the events, and one of every item | `ReadBatchesAsync`, `ReadItemsAsync` | `read_batches`, `read_items`, and `next_batch` for a loop |
   | What such a read returns | `StreamRead<TItem>` | `BatchReader`, `ItemReader` |
   | Where a read starts | `Start.EarliestAvailable`, `.FromNow`, `.AtEnqueuedTime(t)`, `.Resume(checkpoint)` | An enum with the same names |
   | Where a read of one partition can start as well | `PartitionStart.AtSequenceNumber(n)`, `.AfterSequenceNumber(n)`, `.AtOffset(text)`, `.AfterOffset(text)` | An enum with the same names |
   | Where a read ends | `.Until(End.CaughtUp)` | `.until(End::CaughtUp)` |
   | What to do at a gap | `Gaps.Stop`, or a function that returns `GapAction.Continue` or `.Stop` | `gaps::stop`, or a closure |
   | The error after "stop" | `ReadStoppedAtGapException` | `ReadError::StoppedAtGap` |
   | The items | `StreamItem`, with `EventBatch`, `Watermark`, `ModeChange` and `Gap` | `StreamItem::Events`, which holds an `EventBatch`, `::Watermark`, `::ModeChange`, `::Gap` |
   | The two reads as an interface | `IEventReader<TEvent>` | None (point 11) |

2. **In F#, the settings and the hub are the same objects.** A program pipes the partition through `Partition.readBatches`, `Read.until` and `Read.run`. `Gaps.stop` is the ready-made function for gaps.
3. **Rust follows its own habits.** Optional things are set by methods in a chain, a choice is an enum, and what is refused comes as a `Result`. The events and the other items are the same as in .NET.
4. **These names take the place of the older records' provisional ones.** In [decision 0055](0055-where-a-read-can-start.md), *Earliest* is now `EarliestAvailable`, *Newest* is `FromNow`, and *At* a time is `AtEnqueuedTime`. No rule about any of them changes.
5. **They can still change until the first release.**

### The end of a read

6. **A program calls `Until` on the read, before the loop starts:**

   ```csharp
   var batches = hub.Partition("0").ReadBatchesAsync(Start.EarliestAvailable, Gaps.Stop).Until(End.CaughtUp);
   ```

   ```rust
   let mut batches = partition.read_batches(Start::EarliestAvailable, gaps::stop).until(End::CaughtUp);
   ```

   Both kinds of read have it, for a partition and for a group. As decision 0064 says, this end needs `ReadFrom.FilesOnly`, in a group for the hub of every partition. Without `Until`, a read of files only waits for the next file once it has read them all.
7. **After the loop has begun, it is an error:**
   - **In .NET,** the loop has begun once `GetAsyncEnumerator` was called, which `await foreach` does first. `Until` then throws an `InvalidOperationException`. The loop that has begun is not changed by it.
   - **In Rust,** the loop has begun once the program has first polled the reader for a batch or an item. `until` returns the reader and not a `Result`, so the next request gives the error. After it, the reader gives nothing more.

### Until the live hub can be read

8. **As long as Spruit can read files only, opening a hub whose reads would need the live hub is an error.** That is so for files first, for live first, and for files only with `askHub` on, since that asks the hub too. It is so too if the program leaves `ReadFrom` out, since the default is files first for a hub with Capture, and live first for one without. The error names the setting, and says to choose files only for now, with `askHub` off. For `Files.None`, it says that such a hub cannot be read yet.

### Replacing Spruit in a .NET test

9. **`IEventReader<TEvent>` has the two reads and nothing else:**

   ```csharp
   public interface IEventReader<TEvent>
   {
       StreamRead<EventBatch<TEvent>> ReadBatchesAsync(Start start, Func<Gap<TEvent>, GapAction> onGap, CancellationToken cancellationToken = default);
       StreamRead<StreamItem<TEvent>> ReadItemsAsync(Start start, CancellationToken cancellationToken = default);
   }
   ```

   A partition and a group implement it. A class of the program that takes an `IEventReader<TEvent>` can read either, and a test can give it a stand-in: one from a mocking library, or a class of its own with these two methods. The interface is in `Spruit.Core`, since it knows nothing of Event Hubs. The starts of `PartitionStart` are not in it, because a group cannot take them.
10. **It is no way to attach another source.** Spruit's own classes stay closed. A group and a plan take Spruit's own types, so the compiler refuses a stand-in there. The interface between Spruit and its sources stays internal ([decision 0007](0007-connector-interface-stays-internal.md)).
11. **Nothing changes in Rust.** A program there tests its handler with a batch, uses the simulation, or writes a trait of its own.
12. **What a stand-in returns comes from `Spruit.EventHubs.Testing`.** Only Spruit can make a read, a batch or a gap. Decision 0060 already has the package make a batch from a history of events. Two things are added:
    - **A read that gives the items that the test put into it,** batches or items of every kind, and then ends. `Until` and the wait limit of [decision 0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md) can be called on it, so the program's code stays as it is. They change nothing about the items: such a read ends anyway, and it never waits, so it gives no time-out.
    - **A gap,** for a test of the program's own function for gaps.

    Each internal part that this needs is an entry in the list of 0060, point 9. By its point 4, the package has exactly the version of the libraries.

## Consequences

- **A stand-in tests the program and not Spruit.** None of Spruit's rules run behind it. For example, nobody calls the program's function for gaps, unless the stand-in or the test does. Such a read can also hold what no real read gives, which is why 0060 refused it. What happens at a gap, a switch or a restart is still for the simulation to show. The documentation says so where it shows a stand-in.
- **A class that takes the whole hub, and picks its partitions, cannot be tested with a stand-in.** It has to be given its readers, or be tested with the simulation.
- **Spruit's classes can grow.** A new method on a partition does not touch the interface. The interface itself gets no new member before a new major version, since one that a class has to write breaks the stand-ins that exist. Another small interface can be added at any time.
- **Until the live part is built, a program has to write "files only",** also if it would like the default. The same program then does not begin to use the hub, with its costs, on the day when that part comes.
- **`Files.None` means that the hub has no Capture,** and not that there are no files yet.
- **Many .NET programs say `Options` where Spruit says `Settings`.** Spruit's also hold what is required, which options usually do not.
- **`End` is also the name of a type in the AMQP library below Azure's package.** Few programs name that one.
- **The API sketch and the page on [testing a program](../design/testing-programs.md) are changed separately.**

**Not settled here:**

- **Which settings a later build accepts first,** when it has a part of the live reader and not the whole.
- **The names that the testing package gives** to the history, the read and the gap of point 12.
- **The names for groups, plans and runs,** for the wait limit, for a retry strategy, for the other settings, and for the fields of each item.
- **The types of the errors** for settings that are refused and for a hub that cannot be opened, in both languages.
- **In Rust:** how a partition's reads take both kinds of start, when `storage_credential` has to be called, and the type parameters of the readers.
- **What `Read.run` gives back in F#** for each kind of failure ([decision 0049](0049-errors-in-the-fsharp-package.md)).

## Alternatives considered

- **The end as one more argument of the read.** In .NET, both reads would get a second form, and in Rust a second method, since Rust has no optional arguments.
- **Reading the files alone until the live part is built.** Events that only the hub still holds would be left out, and nothing would say so.
- **An interface for each class,** such as `IEventHub`. Many .NET developers look for that first, and the hub could be replaced too. But there would be two names for each thing. And each method added later would break the stand-ins that people wrote by hand, unless it can have a sensible body in the interface.
- **Classes whose methods can be overridden,** as Azure's own clients have them. One name for each thing, and a new method breaks nobody. But Spruit's classes would be open for good, and each method would have to do something sensible on an object with no hub behind it.
- **No stand-in at all.** Each program would use the simulation, or write an interface of its own.
- **What a stand-in returns from the main package,** with public methods, as Azure does it. Every program would see them beside the real ones, although only tests need them.

Small trials on .NET 10, with empty types in the place of Spruit's, compared `IEventReader`, an interface for each class, and classes whose methods can be overridden. Tests with NSubstitute and with a class written by hand passed for all three. Then a method was added to the partition, and the old tests ran without being built again. They passed with `IEventReader` and with the classes that can be overridden, and crashed with an interface for each class. No reader ran.

## References

- [Decision 0050](0050-an-events-read-beside-the-combined-one.md): the read of the events alone, and its function for gaps.
- [Decision 0053](0053-which-source-a-read-uses.md): which source a read uses.
- [Decision 0059](0059-a-hubs-settings-are-plain-data.md): what the settings hold, and the credentials.
- [Decision 0061](0061-the-stream-item-is-a-closed-type.md): the four kinds of item.
- [Decision 0078](0078-files-in-place-of-archive.md): "files" in place of "archive".
