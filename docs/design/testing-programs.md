# Testing a program that uses Spruit

> *How a program's author tests it without Azure. The test states what one partition holds, how Capture writes its files, and when the program starts. The real reader then reads a simulated service, in memory and on simulated time. Whatever is to go wrong has a name in the test, and a fault that is planned and never met fails it.*

> **Status:** design; nothing of it is built, and every name of the testing packages is open. [Decision 0060](../decisions/0060-the-testing-packages-and-their-reach.md) settles the packages and how they reach the reader, and [decision 0092](../decisions/0092-names-for-opening-a-hub-and-reading-it.md) the names of what a program opens and reads. This page is about what a test says and what it may rely on. How Spruit itself
> is tested is in the [testing strategy](testing-strategy.md), except for [the part that concerns the simulation](#how-spruit-tests-itself-with-it).

## Four kinds of test

| Kind | What runs | What it shows | What it cannot show |
| --- | --- | --- | --- |
| The handler alone | The program's handler, on a batch made from a history | The program's own rules, such as what a second cancellation does | Anything about reading |
| A stand-in for the reader, in .NET only | A class of the program, on items that the test gives it | What that class does with what it reads | Whether a real read gives that. None of Spruit's rules run |
| One Capture file | [The file's own read](api.md#read-a-file-that-is-in-memory), through the real decoder | The handler on real events | The switch, live reading, time, going on from a checkpoint |
| A simulation | The real reader over a simulated service | Order, the switch, gaps, restarts, waits | The AMQP library, sign-in, the network |

**What happens at a gap, a switch or a restart is for the simulation to show.** A read that a test fills by itself can hold what no reader gives, such as a switch without its check. So .NET has one only for [a stand-in](#a-stand-in-for-the-reader), and Rust has none: there, a program tests its handler with a batch, uses the simulation, or writes a trait of its own.

## A program that can be tested

A test has to be able to give the program its hub, its checkpoint store and, if it needs one, its clock. Most samples on this page use this service. It refunds an order that is cancelled after it was paid, and writes a report when it has waited 30 seconds for a batch:

```csharp
public sealed class RefundService(EventHub hub, Progress progress, Ledger ledger, TimeProvider clock)
{
    public static readonly EventHubSettings Settings = new(
        "example.servicebus.windows.net",
        "orders",
        Files.Capture(new Uri("https://example.blob.core.windows.net/orders-capture")))
    {
        ConsumerGroup = "refunds",
        ReadFrom = ReadFrom.FilesFirst(acceptedLag: TimeSpan.Zero),
    };

    public Task RunAsync(CancellationToken cancellationToken)
    {
        var plan = new ReadPlan<EventHubsEvent>
        {
            Source = hub.Partition("0"),
            FirstStart = Start.EarliestAvailable,
            OnGap = Gaps.Stop,
            Progress = progress,
        };

        return plan.RunEachAsync(async (assignment, stop) =>
        {
            await foreach (var next in assignment.ReadBatchesAsync(stop).WithWaitLimit(TimeSpan.FromSeconds(30)))
            {
                if (next.TryGetItem(out var batch))
                {
                    ledger.Apply(batch);
                    await assignment.SaveAsync(batch.Checkpoint, stop);
                }
                else
                {
                    ledger.WriteReport(clock.GetUtcNow());
                }
            }
        }, cancellationToken);
    }
}
```

What the program does with an event is in `ledger.Apply`, apart from the loop. So the first test needs no hub:

```csharp
[Fact]
public void An_order_that_is_cancelled_twice_is_refunded_once()
{
    var batch = PartitionHistory.Of<OrderEvent>(OrderJson.Write, firstSequenceNumber: 41)
        .Event(new OrderEvent("O-7", "Paid"), enqueued: At("09:59:59"))
        .Event(new OrderEvent("O-7", "Cancelled"), enqueued: At("10:01:31"))
        .Event(new OrderEvent("O-7", "Cancelled"), enqueued: At("10:01:32"))
        .ToBatch(Origin.Live);
    var ledger = new Ledger();

    ledger.Apply(batch);

    ledger.Refunds.ShouldBe(["O-7"]);
}
```

## A stand-in for the reader

Some code reads by itself, without a plan, and a test only wants to give it two events. In .NET, such a class takes an [`IEventReader<EventHubsEvent>`](api.md#test-a-program) in place of a partition ([decision 0092](../decisions/0092-names-for-opening-a-hub-and-reading-it.md)):

```csharp
public sealed class OrderExport(IEventReader<EventHubsEvent> orders, Ledger ledger)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await foreach (var batch in orders.ReadBatchesAsync(Start.EarliestAvailable, Gaps.Stop, cancellationToken).Until(End.CaughtUp))
        {
            ledger.Apply(batch);
        }
    }
}
```

In production, it gets `hub.Partition("0")` or a group. Because of `Until`, the settings of each hub then have to say files only, as in `ReadFrom.FilesOnly(askHub: false)`. A test gives it a class of its own, or an object from a mocking library:

```csharp
private sealed class OneBatch(EventBatch<EventHubsEvent> batch) : IEventReader<EventHubsEvent>
{
    public StreamRead<EventBatch<EventHubsEvent>> ReadBatchesAsync(
        Start start, Func<Gap<EventHubsEvent>, GapAction> onGap, CancellationToken cancellationToken = default) => TestRead.Of(batch);

    public StreamRead<StreamItem<EventHubsEvent>> ReadItemsAsync(
        Start start, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

[Fact]
public async Task The_export_refunds_a_cancelled_order()
{
    var batch = PartitionHistory.Of<OrderEvent>(OrderJson.Write, firstSequenceNumber: 41)
        .Event(new OrderEvent("O-7", "Paid"), enqueued: At("09:59:59"))
        .Event(new OrderEvent("O-7", "Cancelled"), enqueued: At("10:01:31"))
        .ToBatch(Origin.Files);
    var ledger = new Ledger();

    await new OrderExport(new OneBatch(batch), ledger).RunAsync(CancellationToken.None);

    ledger.Refunds.ShouldBe(["O-7"]);
}
```

- **What the stand-in returns comes from the testing package,** since only Spruit can make a read, a batch or a gap. `TestRead.Of` stands for the call that makes a read from batches, or from items of every kind.
- **Such a read gives its items and then ends.** `Until` and a [wait limit](api.md#when-nothing-comes) can be called on it, so the program's code stays as it is, but they change nothing: the read ends anyway, and never waits.
- **It tests the program, and not Spruit.** Nobody calls the function for gaps, for example, unless the stand-in or the test does. And if a hub's settings don't fit `Until`, only a real read says so. The package can also make a gap, to test that function by itself.
- **It fits a class that is given its reader.** One that takes the whole hub and picks its partitions, like the service above, needs the simulation. So does a plan, which takes only Spruit's own types.

## A simulation

An order is placed and paid. It is cancelled about a minute and a half later, when the first two events are in a file and the third is only in the hub:

```csharp
private static PartitionHistory<OrderEvent> OneOrder() =>
    PartitionHistory.Of<OrderEvent>(OrderJson.Write, firstSequenceNumber: 40)
        .Event(new OrderEvent("O-7", "Placed"), enqueued: At("09:59:57"))      // 40
        .Event(new OrderEvent("O-7", "Paid"), enqueued: At("09:59:59"))        // 41
        .SkipSequenceNumbers(5)
        .Event(new OrderEvent("O-7", "Cancelled"), enqueued: At("10:01:31"));  // 47

// Windows from 09:55 to 10:00, 10:00 to 10:05 and so on. Each file appears 30 seconds after its window.
private static readonly CaptureSchedule FiveMinutes =
    CaptureSchedule.Every(TimeSpan.FromMinutes(5), delay: TimeSpan.FromSeconds(30));

[Fact]
public async Task An_order_that_crosses_from_the_files_to_the_hub_is_refunded_once()
{
    await using var sim = new Simulation(startAt: At("10:01:00"));
    var partition = sim.AddHub("orders", FiveMinutes, consumerGroups: ["refunds"])
        .AddPartition("0", OneOrder());
    var store = sim.CreateStore();
    var ledger = new Ledger();
    var service = new RefundService(sim.Open(RefundService.Settings), Progress.In(store), ledger, sim.Clock);

    var run = await sim.RunToEndOfHistoryAsync(service.RunAsync);

    ledger.Refunds.ShouldBe(["O-7"]);
    run.Of(partition).Delivered.Select(e => (e.SequenceNumber, e.Origin))
        .ShouldBe([(40L, Origin.Files), (41L, Origin.Files), (47L, Origin.Live)]);
    store.Stored(partition).Last().SequenceNumber.ShouldBe(47);
}
```

```rust
#[tokio::test(start_paused = true)]
async fn an_order_that_crosses_from_the_files_to_the_hub_is_refunded_once() {
    let sim = Simulation::starting_at(at("10:01:00"));
    let partition = sim
        .add_hub("orders", five_minutes(), &["refunds"])
        .add_partition("0", one_order());
    let store = sim.create_store();
    let ledger = Ledger::default();
    let service = RefundService::new(sim.open(settings()), Progress::In(&store), &ledger, sim.clock());

    let run = sim.run_to_end_of_history(|stop| service.run(stop)).await.unwrap();

    assert_eq!(ledger.refunds(), ["O-7"]);
    assert_eq!(
        run.of(&partition).delivered(),
        [(40, Origin::Files), (41, Origin::Files), (47, Origin::Live)]
    );
    assert_eq!(store.stored(&partition).last().unwrap().sequence_number, 47);
}
```

```fsharp
[<Fact>]
let ``An order that crosses from the files to the hub is refunded once`` () =
    task {
        use sim = Simulation.startingAt (at "10:01:00")

        let partition =
            sim
            |> Simulation.addHub "orders" fiveMinutes [ "refunds" ]
            |> SimulatedHub.addPartition "0" (oneOrder ())

        let store = sim |> Simulation.createStore
        let ledger = Ledger()
        let service = RefundService(sim.Open RefundService.Settings, Progress.inStore store, ledger, sim.Clock)

        let! outcome = sim |> Simulation.runToEndOfHistory service.Run

        test <@ outcome = Ok() @>
        test <@ List.ofSeq ledger.Refunds = [ "O-7" ] @>

        let delivered =
            (sim.Log.Of partition).Delivered
            |> Seq.map (fun e -> e.SequenceNumber, e.Origin)
            |> List.ofSeq

        test <@ delivered = [ 40L, Origin.Files; 41L, Origin.Files; 47L, Origin.Live ] @>
        test <@ (Seq.last (store.Stored partition)).SequenceNumber = 47L @>
    }
```

- **Nothing in the test says "switch here".** At 10:01:00 the file for 09:55 to 10:00 exists. The reader finds the end of the files, checks the hub at event 41 and goes live. **The program's settings are part of the case.** It accepts no lag, so it does not
  wait for the next file. If it accepted more lag than a Capture window and its delay give, it could find event 47 in the next file. Then the skipped numbers before it would matter. A reader that goes from one file to the next can't tell a skipped number from a missing file, so it gives a gap item ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)), and this program would stop before 47.
- **`sim.Open` takes the settings that the program has in production,** and no credential. It gives a real hub object, and reaches no network. It fails for a hub that the simulation does not have. A partition or a consumer group that it does not have gives the service's error, when a read first needs it.
- **The simulation owns everything that tells time or keeps state:** the hubs, the stores, the clock and the log. So a fault that is planned on a store which the program never uses is noticed: it is [not met](#what-is-planned-must-be-met). The simulation also disposes the hubs that it opened; to dispose one twice does no harm.
- **The test compares typed values, and not the log as text.** How often the reader checks something is its own business. The log can also be written as text, for a person who reads a failure. That text may change in any release.
- **The last position in the store is compared, and not the list of saves.** How events fall into batches is free. That 47 is the last one is certain here, since the history has no later event. Where it has one, a test asks for "47 or later", or sets `sim.LargestBatch = 1` and looks for 47 among the saves.
- **The run ends at 10:05:30, and not at event 47:** that is when the last file appears, and until then something could still happen.

## What a test states

A test states three things, and the simulation works out the rest:

- **A history for each partition:** its events, with sequence numbers and enqueued times, in the program's own type and written by its own serializer. An event can also have [properties, or be an AMQP message](#events-as-amqp-messages).
- **The schedule of Capture,** or none for a hub without Capture.
- **The time at which the program starts.**

A history cannot contradict itself by accident. The files and the hub both come from it, so an event that is in both has the same number and enqueued time in each, and the same offset too, as on a hub with one region. Which of them has it at a given moment follows from the schedule, and from what is planned. They [do not hold the same of each event](#the-same-event-in-the-files-and-in-the-hub), since in Azure they don't either. Apart from that, **every way in which the service is to behave differently has a name,** and is planned on a partition:

| Planned in the test | What changes in the service | What can follow |
| --- | --- | --- |
| `RemovedBelow(69, atTime: …)` | The hub no longer holds the events below 69 | The reader stays in the files, or goes back to them. If no source holds its place: a gap |
| `CaptureStalls(from: …)`, with an end if wanted, or `CaptureStalls(onEvent: 47)` | No more files appear | The reader goes live. A read of files only gives a gap if it knows of a later event, and otherwise only a warning. If it [ends when caught up](api.md#end-when-caught-up), it gives neither for the stall |
| `DeliveryHeld(onEvent: 47, until: …)` | The hub names 47 as its newest event, and delivers it later | A wait |
| `LiveDiffers(onEvent: 41, …)` | The hub has another event under 41, with another enqueued time | If the reader compares the two: a gap with the reason `position-mismatch`, and an error if it cannot go on ([decision 0062](../decisions/0062-another-event-under-the-same-number.md)) |
| `LinkDrops(atTime: …)`, `LinkSilent(…)`, `ReceiverRefused(…)` | A link closes or falls silent, or a receiver is refused | A new connection, a wait, a change to the files, a gap, or an error. With a coordinator, a refusal can also mean that the partition has a new owner |
| `FileMissing(…)`, `FileDamaged(…)`, `FileInArchiveTier(…)` | One file is not there, or cannot be read | An error, if the reader needs a file that it has listed and cannot read ([decision 0070](../decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)). A file that never appeared can show as a possible gap: if the read goes on from the last event of one file to the first event of a later one, and that is more than one higher, there is a gap item ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)) |

Removal is planned as steps, and not as an age. The hub [does not remove events at an exact age](known-limitations.md#retention-is-not-an-exact-age).

### The same event in the files and in the hub

The hub delivers a whole AMQP message. Capture keeps less of it: some values change their type, and in place of others it writes an error text. [Decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) has what was measured. The simulation makes both forms from one message: **the hub gives what AMQP carries, and the file holds what Capture stored for that kind of value in those measurements.** A test does not plan this. For example:

| Property in the message | The hub gives | The file holds | The program gets, in the common view |
| --- | --- | --- | --- |
| The boolean `true` | `true` | The integer 1 | The signed 64-bit integer 1, from both |
| 0.1 as a `float` | That `float` | The `double` 0.10000000149011612 | That `double`, from both |
| A `decimal128` | The decimal | An error text | No such property, from both. The event says that something was dropped |
| An unsigned 64-bit number above the largest signed one | The number | A negative number | No such property from the hub, and the event says so. The negative number from the file, with no sign that it is wrong |

So a test shows what the program will really get. A property that was sent as `true` arrives as the number 1. A handler that looks for `true` then takes its other branch, and a test can show it. `ToBatch` follows the same rules, for the origin that it is given.

- **What was not measured is not guessed.** Every ordinary number, string or boolean is covered by its type. Where no measurement says what Capture stores for a kind of value in its place in the message, the simulation makes no file from it, and no batch as if from a file: the test fails, and names the event and the value. The same event can still be read live.
- **Three types stopped Capture** in our measurements, each tried with one value, as an application property and as the message's body: a `decimal32`, a `decimal64`, and an AMQP character above U+FFFF. A string may hold such a character. If Capture is to write such an event, the test has to plan what follows, with `CaptureStalls(onEvent: …)`, or it fails when the program opens the hub. A batch as if from a file can't be made of such an event at all. The whole Capture window that holds the event is then missing from the files, with the ordinary events in it, and so is everything after it until the stall ends. Live, the reader drops such a property and says so, and gives such a body as its encoded bytes.
- **What this cannot show:** Spruit's own rules for both forms come from the same measurements. A mistake there would be in the reader and in the simulation, and the test would pass. Only a comparison with real files and a real hub finds it.

### Events as AMQP messages

There are three ways to give an event:

| The test gives | What the event can have |
| --- | --- |
| **A value of the program's own type,** as in the samples above | A body, and properties if the test adds them |
| **An authored message** | What the test writes: the body, the message's own fields such as its id, the application properties and the annotations, each value with its AMQP type. So a test can also have what only another sender would send |
| **A recorded message** | What a real hub delivered. A [tool](https://github.com/pcshrosbree/spruit/issues/155) is to record a range of a partition: each message as it arrived, before Spruit decodes it |

```csharp
private static PartitionHistory<OrderEvent> PaidWithProperties() =>
    PartitionHistory.Of<OrderEvent>(OrderJson.Write, firstSequenceNumber: 40)
        .Event(new OrderEvent("O-7", "Paid"), enqueued: At("09:59:59"),
            properties: new() { ["retry"] = true, ["total"] = 12.5m });
```

In .NET, the type of the value decides the AMQP type: a `bool` is a boolean, and a `decimal` is a `decimal128`. The program gets `retry` as the number 1. It does not get `total`, and the event says that this property was dropped.

- **A recorded message is what the hub gives,** with its own sequence number, offset and enqueued time. The simulation makes the files from it as from every other message, where it can. It can't always: two times [arrived with the same bytes](../../spikes/results/fidelity-run.md), and Capture stored them in different forms. Where a message leaves that open, the test needs the real file, or it fails.
- **A recording holds what arrived,** which can differ from what was sent. It keeps more than Capture's files do, so those cannot take its place.
- **Real Capture files can be used too,** alone or with a recording. The test gives each file with its name and the time at which it appeared, since its bytes hold neither, and no schedule. An event that is both in a file and in the recording must have the same number and time in each, and the same values as [the event model](../../spec/event-model.md) compares them. If it doesn't, the history is refused, unless the test names the difference. Another offset is allowed: a hub with a second region can give an event another one ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)). That Capture stores a value in another form is no such difference. If only the values differ, and the test allows it, a reader that compares the two warns and counts it, and gives no gap.
- **Real data ends somewhere.** A history made from it says which range it covers, for the files and for the hub apart: files alone say nothing about the hub. If the test gives no range, only the events themselves are known. A read that needs more than is known fails the test, and gets no gap, because nobody knows what was there.
- **A recording holds real data.** Whoever records a hub decides who may see the file.
- **The messages go to the program under test,** and not to a hub. The simulation gives them to the reader, so the AMQP connection is not exercised. The tool is to play recordings back as well. How it gives them to a reader is open ([#155](https://github.com/pcshrosbree/spruit/issues/155)).
- **The recordings that keep the simulated service true** hold more: also [what a client asked](#can-the-simulated-service-be-wrong), and every answer of the service. Whether both kinds have one form is open.

### What is planned must be met

A fault that is planned for the wrong moment changes nothing, and the test would pass without having tested anything. So a run call checks at its end that everything planned was *met*: a request of the reader, a save or a load got another answer because of it, or had to wait for one. If something was not, the call
fails and names it, and if the program failed as well, its failure is inside. If all was met, the test gets the program's own failure as it is.

- **A fault at an operation must always be met:** a save that fails, a refused receiver, a link that drops, a damaged file.
- **A state of the world must be met too, unless the test says that it expects otherwise:** a removal, Capture that stalls, a delivery that is held. That is for a test such as "a removal in the hub does not touch a read with `ReadFrom.FilesOnly(askHub: false)`". The expectation is checked as well: the run fails if the state was met after all. (*Not met* means that no answer changed because of it, and nothing had to wait for it. It does not show that the reader asked nothing.)
- **What can change nothing is refused when it is planned,** such as a failed save at an event that the history does not have.
- **What is meant for a second run is planned after the first.**

### Two tests that every reader needs

The checkpoint's event is gone from both sources, and the program's rule says stop:

```csharp
[Fact]
public async Task A_checkpoint_whose_event_is_gone_from_both_sources_stops_the_read()
{
    await using var sim = new Simulation(startAt: At("10:50:01"));
    var partition = sim.AddHub("orders", FiveMinutes, consumerGroups: ["refunds"])
        .AddPartition("0", OneOrder()
            .SkipSequenceNumbers(21)
            .Event(new OrderEvent("O-8", "Placed"), enqueued: At("10:49:00")));  // 69
    partition.CaptureStalls(from: At("09:55:00"));        // no file ever appears
    partition.RemovedBelow(69, atTime: At("10:50:00"));   // and the hub no longer has them
    var store = sim.CreateStore();
    store.Seed(partition.CheckpointAfter(41));
    var service = new RefundService(sim.Open(RefundService.Settings), Progress.In(store), new Ledger(), sim.Clock);

    var stopped = await Should.ThrowAsync<ReadStoppedAtGapException>(
        () => sim.RunToEndOfHistoryAsync(service.RunAsync));

    stopped.Gap.LastKnown!.SequenceNumber.ShouldBe(41);
    stopped.Gap.NextFound!.SequenceNumber.ShouldBe(69);
}
```

A reader that opened the hub behind 41 and trusted what came would deliver 69 and report nothing.

In the second, only the hub has lost event 41, and a file still holds it. The check before a switch then fails, and that alone gives no gap ([decision 0054](../decisions/0054-a-chosen-switch-needs-the-position-in-both-sources.md)). The reader stays in the files and waits for the next one:

```csharp
[Fact]
public async Task A_reader_stays_in_the_files_when_the_hub_has_lost_its_place()
{
    await using var sim = new Simulation(startAt: At("10:01:40"));
    var partition = sim.AddHub("orders", FiveMinutes, consumerGroups: ["refunds"])
        .AddPartition("0", PartitionHistory.Of<OrderEvent>(OrderJson.Write, firstSequenceNumber: 40)
            .Event(new OrderEvent("O-7", "Placed"), enqueued: At("09:59:57"))       // 40
            .Event(new OrderEvent("O-7", "Paid"), enqueued: At("09:59:59"))         // 41
            .Event(new OrderEvent("O-7", "Cancelled"), enqueued: At("10:01:31")));  // 42, with no number skipped
    partition.RemovedBelow(42, atTime: At("10:01:35"));   // the hub has 42, and no longer 41
    var service = new RefundService(sim.Open(RefundService.Settings), Progress.In(sim.CreateStore()), new Ledger(), sim.Clock);

    var run = await sim.RunToEndOfHistoryAsync(service.RunAsync);

    run.Of(partition).Delivered.Select(e => (e.SequenceNumber, e.Origin))
        .ShouldBe([(40L, Origin.Files), (41L, Origin.Files), (42L, Origin.Files)]);
}
```

If the reader reported a gap, the program's rule would stop the read, and the test would fail. So this history skips no number: with `OneOrder()`, the step from 41 to 47 would lie between two files, and would be a possible gap ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)). The test also assumes that the reader does not count Capture as stalled before the file appears at 10:05:30. With a setting that lets it do so, it would go live without its place and report a gap, and that would be right. The setting's name and default are open ([#28](https://github.com/pcshrosbree/spruit/issues/28)).

The test does not say that the reader never goes live. Once it has event 42 from the file, it can check the hub at that event, and may then switch.

### What the simulation refuses, and what it doesn't

When a program opens a hub or reads from it, the simulation refuses only what the service would refuse. **A program whose settings name a container can open a simulated hub where Capture was never switched on:** that is a case that a program may meet. The reader then finds an empty list of files. A program whose settings say that the hub has no Capture reads the hub alone. Live first is then the default, and the only choice allowed. With files first or files only, opening the hub fails, as it does without a simulation ([decision 0063](../decisions/0063-a-hub-without-capture.md)).

## Time

**Reading, checking and saving take no simulated time,** unless the test says so. In the sample below, the program has read the file, saved, and asked for its next batch while the clock still says 10:01:00.

Four times are kept apart: when an event was enqueued, when a file or a message can be had, the time of day, and the time that has passed. The call says who moves time:

| Call | What moves time |
| --- | --- |
| `RunToEndOfHistoryAsync(program)` | The simulation: when everything is idle, the clock jumps to the next thing that can happen. It stops the program at the end |
| `RunForAsync(span, program)` | The same, for a span |
| `RunUntilAsync(program, signal)` | The same, until the signal comes. If nothing is left that could bring it, the call fails with the log ([rule 4](#the-rules)) |
| `Start(program)`, then `AdvanceAsync(span)` or `AdvanceUntilAsync(signal)` | The test. `AdvanceUntilAsync` goes on until the signal comes, and fails like `RunUntilAsync`. `StopAsync()` on the run ends it, and checks what was planned |

A signal is an assignment that has ended, a place that the store has reached (`store.SavedThrough(partition, 47)`), a save that is held, a task of the program's own, or several of these together. A run's log comes from the run: the automatic calls return it, and what `Start`
returns has it. `sim.Log` has everything that happened in the simulation.

```csharp
[Fact]
public async Task A_report_is_written_after_thirty_quiet_seconds()
{
    await using var sim = new Simulation(startAt: At("10:01:00"));
    sim.AddHub("orders", FiveMinutes, consumerGroups: ["refunds"]).AddPartition("0", OneOrder());
    var ledger = new Ledger();
    var service = new RefundService(sim.Open(RefundService.Settings), Progress.In(sim.CreateStore()), ledger, sim.Clock);

    await using var run = sim.Start(service.RunAsync);
    await sim.AdvanceAsync(TimeSpan.FromSeconds(29.999));
    ledger.Reports.ShouldBeEmpty();

    await sim.AdvanceAsync(TimeSpan.FromMilliseconds(1));
    ledger.Reports.ShouldBe([At("10:01:30")]);

    await run.StopAsync();
}
```

### The rules

1. **Time does not move by itself while the program has something in hand:** an item or a time-out, from before it is offered until the program asks again or the read ends, and a call of its function for gaps until that returns. Every save and load counts as well. There are two exceptions: a store that itself waits for the simulation's clock, such as before another try, and a save that the test holds. While the program only waits for one of these, it counts as idle, even with a batch in hand.
2. **A history has ended when nothing is left that could give the program an item or an error:** no file with events to appear, no message to deliver, nothing planned that is still to happen, no connection or request that the reader is repeating, and no set time of the reader that is running and could end in one, such as the time after which Capture counts as stalled. The program's own wait limit does not keep a run going. Nor do checks that the reader repeats, once another round could change nothing. A group that waits for a quiet partition ends too, and the log says what the merge still holds. What is due at the last moment is finished first: the delivery, the program's work on it, and its save. **This rule has to be shown by building it.** Until it is shown for groups, their tests use `RunUntilAsync`.
3. **A run that ends without an error and read nothing fails,** if no reader was opened, or if one was and it delivered none of the events that it could have had. If the program failed, the test gets that failure, and not this one.
4. **A run that is idle, with nothing left that could bring its end or its signal, fails at once** and says what it waits for. A test need not wait for a limit to pass. What only repeats, such as the program's wait limit, does not count as such a thing where the simulation can tell that another round changes nothing. Where it cannot tell, the limit in real time ends the run (rule 6).
5. **In .NET, a timer of the program's own never moves time by itself.** It fires when time passes it for another reason.
   - In an automatic run, a guard around real work therefore does not fire early. A program that waits for its own timer before it goes on, such as a back-off, stalls the run. The run then fails, and names the timer and `Start`: at once where rule 4 can tell, and otherwise at the limit in real time.
   - After `Start`, `AdvanceAsync` waits until the program is idle under rule 1 or waits only for a timer of the simulation's clock. It then moves time, and stops at each such timer: the timer fires, and the call says how far it got. Before it returns, it finishes all the work that is possible at the time it has reached, such as a delivery or a time-out, the program's work on it, and its save. What is left then only waits for a later time, or for the test, as a held save does. So this is how a back-off is tested.
6. **A run has a limit in real time.** When it is reached, the run ends with the simulated time, the timers that are pending, the log and the last position stored. It cannot stop a .NET program that ignores its token, a handler that blocks its thread, or a Rust task that never
   gives way.
7. **In Rust, the simulated clock is tokio's paused clock,** and the time of day is computed from it, so that the two cannot part. The first run call checks that the clock is paused. **Rules 1 and 5 do not hold there while the runtime has nothing to run:** tokio then moves time to the next timer, whoever set it, even if the program has a batch in hand and waits for work on another thread. So a guard around work on another thread fires early. And a timer in a task that the program spawned may not be seen at the last instant of an advance, so such a test waits for a signal of the program's.
8. **When a program under `Start` fails, the next step reports it,** and not some later comparison. In Rust, each step returns a `Result` that must be used.

## Saves that fail

A save can fail before the store has it, or after, when only the answer is lost. The program gets the same error for both ([decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md)), and what comes after a restart differs. So both need a test:

```csharp
public static TheoryData<SavePoint, long[]> Cases => new()
{
    { SavePoint.BeforeItIsStored, [47, 48] },   // 47 comes again
    { SavePoint.AfterItIsStored, [48] },        // it doesn't
};

[Theory, MemberData(nameof(Cases))]
public async Task A_failed_save_of_47_refunds_once(SavePoint point, long[] afterRestart)
{
    await using var sim = new Simulation(startAt: At("10:01:00"));
    var partition = sim.AddHub("orders", FiveMinutes, consumerGroups: ["refunds"])
        .AddPartition("0", OneOrder().Event(new OrderEvent("O-8", "Placed"), enqueued: At("10:01:32")));  // 48
    sim.LargestBatch = 1;                       // so that 48 is not in the batch of 47
    var store = sim.CreateStore();
    var ledger = new Ledger();
    store.FailSaveAt(partition, 47, point);

    var first = new RefundService(sim.Open(RefundService.Settings), Progress.In(store), ledger, sim.Clock);
    await Should.ThrowAsync<SaveNotConfirmedException>(() => sim.RunToEndOfHistoryAsync(first.RunAsync));

    // The service starts again, on the same store and the same ledger.
    var second = new RefundService(sim.Open(RefundService.Settings), Progress.In(store), ledger, sim.Clock);
    var run = await sim.RunToEndOfHistoryAsync(second.RunAsync);

    run.Of(partition).Delivered.Select(e => e.SequenceNumber).ShouldBe(afterRestart);
    ledger.Refunds.ShouldBe(["O-7"]);
}
```

- **A fault names its partition,** since event 47 can exist in each of them. It hits the first save that covers 47, once, whatever other events that batch has, and that save as a whole, with all the tries that the store makes.
- **A restart is a second service on the same store.** No call says "restart".
- **"It doesn't come again" is shown by what does come.** A second run that did nothing would otherwise pass. So the history has a later event.
- **The store keeps loads, attempts and stored saves apart,** for each partition.

## Two copies of a program

This part comes with the [coordinator](coordination.md). The simulation gives a coordinator with the real rule for a conditional save. **It has no switch that makes it refuse:** a test that states the answer would pass even if the store never compared anything.

To test a late save, the test holds it. The first copy's save of 47 stops before it is stored, the partition goes to the second copy, and then the test lets the save go. It must be refused, and change nothing, and the second copy, which looks up its place when it gets the partition, must get 47 again. With the save held after it is stored,
the second copy goes on after 47.

- **A hold is for one owner's save, and for one grant of the partition.** An owner's name can come back later; the hold does not.
- **If both read live, the new owner's receiver cuts off the old one's,** since it has the higher epoch, as at the real hub.
- **In Rust, the two copies have to be stepped together.** A save that is held inside a program that nobody polls never gets its answer. How such a test is written is open.

## Can the simulated service be wrong?

Yes, and then every test on it can pass although the program fails with the real one. Three rules are to keep that small:

1. **Each rule of the simulated service names its evidence:** a measurement in the [spikes' results](../../spikes/README.md), or Microsoft's documentation. A rule without any is marked as assumed.
2. **A measured fact is a recording** of what was asked and what the service answered. It is replayed against the simulated service on every change. The program that made the recording is run again against a real hub by hand.
3. **Each recording has a control that must fail:** a simulated service with that one rule broken.

The first recordings are still to be made. What is known so far is what clients got. For example, a receiver that opens at a position which the hub no longer holds began, in one run with one client, [at the oldest event that it did hold](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps), and not with an error. The first of the
[two tests above](#two-tests-that-every-reader-needs) rests on that.

## How Spruit tests itself with it

- **The reader's rules [do no I/O](reader.md#the-rules-and-the-driver).** So most of them, such as decisions [0053](../decisions/0053-which-source-a-read-uses.md), 0054 and [0057](../decisions/0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md), can be tested as lists of cases, with nothing to wait for. The simulation tests the rest.
- **Each guard has a test that fails without it.** The first are for three wrong readers: one that takes any first live event for the one it looked for; one that resumes behind its checkpoint instead of at it; and one that stops looking at the end of a partition.
- **What the reader reports to the simulation is tested in the same way.** A stage that forgets to report makes time move early, and nothing else would notice.
- **Both languages read the same cases:** the history, the schedule, and the stream that is expected, which a person has written or checked.

## What comes when

| First release | With the coordinator | Later |
| --- | --- | --- |
| Histories, and batches made from them | The coordinator, its owners, and moving a partition | Histories from real Capture files, alone or with a recording |
| The message's own fields, properties and annotations with their AMQP types, and what the files and the hub hold of them | | Recorded messages. They need the [tool](https://github.com/pcshrosbree/spruit/issues/155), and a form for a recording |
| | | Bodies other than ordinary bytes, and the native view of a live event, once the reader has it |
| Hubs, partitions, and Capture with a schedule or without | Saves that are held | The other planned faults, each with its first test |
| `Open`, the clock, and the calls that run or step a program | | Two hubs in one group |
| The store, with saves and loads that fail, and a saved position to start from | | |
| `RemovedBelow`, `CaptureStalls` and `DeliveryHeld` | | Requests for a file that fail or are throttled. How a test asks for them is open |
| The log as typed values, for each run and partition | | |

Properties are in the first release because many programs use them. Without them, no test could show that a handler gets the number 1 where `true` was sent.

Two of the planned faults are in the first release because every program has to say what happens at a gap, and must be able to test it. The third is there for a hub that has a newer event than it has delivered. Nothing else can state that.

## What is still open

- **All names of the testing packages,** also of the read and the gap for a stand-in, and in which release those two come.
- **How the simulation learns that everything is idle,** above all in Rust, and the rule for the end of a history (rule 2).
- **How a run call gives both the log and what the program returned,** in each language, and the log of a run that failed.
- **The default values, range and precision of [the reader's set times](api.md#the-readers-set-times),** but for the default of the live link's silence. They are settings of the hub, which a test can read, so that it can move the clock past them ([decision 0067](../decisions/0067-the-readers-set-times.md)).
- **A receiver that opens and gives nothing.** [Decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md) says what an ordinary live read does then, and a read after a break. [Decision 0187](../decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md) says what the reader does if it happens during a switch to live after Capture has stalled. What ends a simulated run in that case is open.
- **Whether the simulated files are real Avro files** that go through the decoder. Either way, they hold each value in the form that Capture stores.
- **How a test writes an AMQP value** for which its language has no type of its own.
- **What form a recording has** ([#155](https://github.com/pcshrosbree/spruit/issues/155)).
- **How two Rust programs are stepped together.**
- **A test that finds a reader which opens the live link too early.**

## What this rests on

**Nobody has built the simulation.** Small trials, none of them with a real reader, showed parts of it:

- The rule that time stands while a program has *an item* in hand was too narrow. A time-out is no item, and in 198 of 200 runs of a test like the one above, the report was missing after the advance. So rule 1 names everything that a program is handed.
- A save that is held in a Rust program which nobody polls did not get its answer.
- What Capture stores for a value was measured on a real hub, with one or a few values of each type ([decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md)).
- The samples of this page were compiled against stubs that have only signatures.

Nobody has tried a group, two hubs or a silent link.
