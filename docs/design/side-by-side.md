# The same tasks with both libraries

> *Two tasks, each written with Microsoft's Azure SDK and with Spruit, in C#, F# and Rust: read a partition from its oldest stored event on, and run a service that goes on where it stopped. Microsoft's side was compiled against its published packages. Spruit's side is a sketch: nothing of it is usable yet, and its names can change.*

> **Status:** design and set-up. Spruit's reader is stage 3 of the [roadmap](../../ROADMAP.md), and its F# package stage 5. Until then an F# program can use the .NET API. None of the code on this page was run.

[Why Spruit](why-spruit.md) says what Spruit will add, and what it does not do. This page only shows the code.

- **Microsoft's side** uses `Azure.Messaging.EventHubs` and `Azure.Messaging.EventHubs.Processor` 5.12.2, `Azure.Storage.Blobs` 12.30.2 and `Apache.Avro` 1.12.2, and in F# also `FSharp.Control.TaskSeq` 1.1.1.
  In Rust: `azure_messaging_eventhubs` 0.17.1, `azure_messaging_eventhubs_checkpointstore_blob` 0.11.0, `azure_storage_blob` 1.2.0-beta.1, `azure_core` 1.2.0-beta.2 and `apache-avro` 0.23.0. The two betas are what Microsoft's own crates require. The Event Hubs crate requires `azure_core` 1.2.0-beta.2 or later in 1.x, and the crate for the checkpoint store requires `azure_storage_blob` 1.2.0-beta.1 or later in 1.x.
- **Spruit's side** follows [the sketch of the public API](api.md).
- **On both sides** the imports are left out, `credential` is one of the Azure SDK's, and the program's own function gets an event's sequence number and body. Every event is taken to have an ordinary body of bytes.
- **In F#,** Spruit's `hub` is opened with the same settings as in C#.

## Read a partition from its oldest stored event on

The program reads all that Capture has stored for partition 0, and goes on with the live events. It must not pass over a break between the two without a word. If both sources hold events, the lowest sequence number in the files is taken to be no greater than the lowest still in the hub.

Microsoft's library reads the hub. So on that side the program itself lists the files, decodes them, remembers the last event, opens the hub at that event, and checks that it is there.

### C# version

With the Azure SDK, after Microsoft's pages on [`PartitionReceiver`](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.primitives.partitionreceiver) and [captured files](https://learn.microsoft.com/azure/event-hubs/explore-captured-avro-files):

```csharp
static async Task ReadPartitionAsync(TokenCredential credential, CancellationToken cancellationToken)
{
    (long Number, string Offset)? last = null;

    // The files, in the order of their names. With Capture's default names, that is the order of time, but within one second `_10` comes before `_2`.
    var container = new BlobContainerClient(new Uri("https://example.blob.core.windows.net/orders-capture"), credential);

    await foreach (BlobItem blob in container.GetBlobsAsync(new GetBlobsOptions { Prefix = "example/orders/0/" }, cancellationToken))
    {
        await using Stream file = await container.GetBlobClient(blob.Name).OpenReadAsync(cancellationToken: cancellationToken);
        using var records = DataFileReader<GenericRecord>.OpenReader(file);

        while (records.HasNext())
        {
            GenericRecord record = records.Next();
            var number = (long)record["SequenceNumber"];
            await HandleAsync(number, (byte[])record["Body"], cancellationToken);
            last = (number, (string)record["Offset"]);
        }
    }

    // The hub, from the last event of the files, that event included.
    EventPosition start = last is { } l ? EventPosition.FromSequenceNumber(l.Number, isInclusive: true) : EventPosition.Earliest;

    await using var receiver = new PartitionReceiver(
        "$Default", "0", start, "example.servicebus.windows.net", "orders", credential);

    while (true)
    {
        foreach (EventData e in await receiver.ReceiveBatchAsync(100, cancellationToken))
        {
            if (last is { } expected)
            {
                // The first event has to be the one that the files ended with.
                if (e.SequenceNumber != expected.Number || e.OffsetString != expected.Offset)
                {
                    throw new InvalidOperationException($"Events after {expected.Number} may be missing.");
                }

                last = null;
                continue;
            }

            await HandleAsync(e.SequenceNumber, e.EventBody.ToMemory(), cancellationToken);
        }
    }
}
```

With Spruit:

```csharp
var settings = new EventHubSettings(
    "example.servicebus.windows.net",
    "orders",
    Files.Capture(new Uri("https://example.blob.core.windows.net/orders-capture")))
{
    ReadFrom = ReadFrom.FilesFirst(acceptedLag: TimeSpan.FromMinutes(1)),
};

await using var hub = new EventHub(settings, credential);

await foreach (EventBatch<EventHubsEvent> batch in hub.Partition("0").ReadBatchesAsync(Start.EarliestAvailable, Gaps.Stop, cancellationToken))
{
    foreach (EventHubsEvent e in batch)
    {
        await HandleAsync(e.SequenceNumber, e.Body, cancellationToken);
    }
}
```

### F# version

With the Azure SDK:

```fsharp
let readPartition (credential: TokenCredential) (cancellationToken: CancellationToken) =
    task {
        let mutable last = None

        // The files, in the order of their names. With Capture's default names, that is the order of time, but within one second `_10` comes before `_2`.
        let container = BlobContainerClient(Uri "https://example.blob.core.windows.net/orders-capture", credential)

        for blob in container.GetBlobsAsync(GetBlobsOptions(Prefix = "example/orders/0/"), cancellationToken) do
            use! file = container.GetBlobClient(blob.Name).OpenReadAsync(cancellationToken = cancellationToken)
            use records = DataFileReader<GenericRecord>.OpenReader file

            while records.HasNext() do
                let record = records.Next()
                let number = record["SequenceNumber"] :?> int64
                do! handle number (ReadOnlyMemory(record["Body"] :?> byte[])) cancellationToken
                last <- Some(number, record["Offset"] :?> string)

        // The hub, from the last event of the files, that event included.
        let start =
            match last with
            | Some(number, _) -> EventPosition.FromSequenceNumber(number, isInclusive = true)
            | None -> EventPosition.Earliest

        use receiver =
            new PartitionReceiver("$Default", "0", start, "example.servicebus.windows.net", "orders", credential)

        while true do
            let! events = receiver.ReceiveBatchAsync(100, cancellationToken)

            for e in events do
                match last with
                | Some(number, offset) when e.SequenceNumber <> number || e.OffsetString <> offset ->
                    invalidOp $"Events after {number} may be missing."
                | Some _ -> last <- None // The event that the files ended with.
                | None -> do! handle e.SequenceNumber (e.EventBody.ToMemory()) cancellationToken
    }
```

With Spruit:

```fsharp
let readPartition (hub: EventHub) cancellationToken =
    hub
    |> EventHub.partition "0"
    |> Partition.readBatches Start.EarliestAvailable Gaps.stop
    |> Read.run
        (fun batch token ->
            task {
                for e in batch do
                    do! handle e.SequenceNumber e.Body token

                return GoOn
            })
        cancellationToken
```

### Rust version

With the Azure SDK:

```rust
async fn read_partition(credential: Arc<dyn TokenCredential>) -> Result<(), Error> {
    let mut last: Option<(i64, String)> = None;

    // The files, in the order of their names. With Capture's default names, that is the order of time, but within one second `_10` comes before `_2`.
    let container = Url::parse("https://example.blob.core.windows.net/orders-capture")?;
    let container = BlobContainerClient::new(container, Some(credential.clone()), None)?;
    let mut blobs = container.list_blobs(Some(BlobContainerClientListBlobsOptions {
        prefix: Some("example/orders/0/".into()),
        ..Default::default()
    }))?;

    while let Some(blob) = blobs.try_next().await? {
        let name = blob.name.ok_or("a blob without a name")?;
        let file = container.blob_client(&name).download(None).await?.body.collect().await?;

        for record in Reader::new(&file[..])? {
            let Value::Record(fields) = record? else {
                return Err("not a Capture record".into());
            };
            let (mut number, mut offset, mut body) = (None, None, Vec::new());
            for (field, value) in fields {
                match (field.as_str(), value) {
                    ("SequenceNumber", Value::Long(x)) => number = Some(x),
                    ("Offset", Value::String(x)) => offset = Some(x),
                    ("Body", Value::Union(_, x)) => {
                        if let Value::Bytes(x) = *x {
                            body = x;
                        }
                    }
                    _ => {}
                }
            }
            let (number, offset) = number.zip(offset).ok_or("a record without its position")?;
            handle(number, &body).await?;
            last = Some((number, offset));
        }
    }

    // The hub, from the last event of the files, that event included.
    let location = match &last {
        Some((number, _)) => StartLocation::SequenceNumber(*number),
        None => StartLocation::Earliest,
    };
    let client = ConsumerClient::builder()
        .open("example.servicebus.windows.net", "orders".into(), credential)
        .await?;
    let receiver = client
        .open_receiver_on_partition(
            "0".into(),
            Some(OpenReceiverOptions {
                start_position: Some(StartPosition { location, inclusive: true }),
                ..Default::default()
            }),
        )
        .await?;
    let mut events = receiver.stream_events();

    while let Some(event) = events.next().await {
        let event = event?;
        let number = event.sequence_number().ok_or("no sequence number")?;

        // The first event has to be the one that the files ended with.
        if let Some((expected, offset)) = last.take() {
            if number != expected || event.offset().as_deref() != Some(offset.as_str()) {
                return Err(format!("events after {expected} may be missing").into());
            }
            continue;
        }
        handle(number, event.event_data().body().unwrap_or_default()).await?;
    }
    Err("the live stream has ended".into())
}
```

With Spruit:

```rust
let settings = EventHubSettings::new(
    "example.servicebus.windows.net",
    "orders",
    Files::capture("https://example.blob.core.windows.net/orders-capture")?,
)?
.read_from(ReadFrom::FilesFirst { accepted_lag: Duration::from_secs(60) });
let hub = EventHub::new(settings, credential)?;
let mut batches = hub.partition("0").read_batches(Start::EarliestAvailable, gaps::stop);

while let Some(batch) = batches.next_batch().await? {
    for event in batch.events() {
        handle(event.sequence_number(), event.body().unwrap_or_default()).await?;
    }
}
```

### What differs

- **Where it starts:** the code for the Azure SDK starts with the oldest file. If Capture was switched on late, or old files have been deleted, the hub can hold older events, and that code passes over them. Spruit is to start at the oldest event in either source.
- **When it goes live:** that code opens the hub as soon as it has read the files that it listed. Spruit's reader waits for the next file as long as that keeps it within the accepted lag, here one minute.
- **What it compares at the switch:** that code compares the event's number and offset. Spruit's reader compares the enqueued time as well. If the number matches but the time differs, it gives a gap item at once. If only the offset differs, see the next point.
- **With a second region,** that code can stop with an error at the switch even if the hub returned the right event. It compares the offset as text. In [our one run with two regions](../../spikes/results/geo-replication-run.md#captures-files-and-readers-have-different-offsets), the hub's offset differed from the one in Capture's file for the same event in all 1,123,570 comparisons. With one region, the two were the same in all 18,400. Spruit's reader is to go on if only the offset differs, and to say with a gap item that the join is unproven ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)). The Spruit code above stops at that item too, because it stops at every gap. To go on, a program has to let this reason pass.
- **If the hub no longer has the event,** that code stops with an error. Spruit's reader stays with the files if the switch was its own choice, and the next file may close the break. If it has to go live, because Capture has stalled, it gives a gap item, and here the read then stops.
- **If the hub gives nothing,** that code waits and says nothing, with its check still open. For a switch by choice, Spruit's check has a time limit, and the reader then goes on with the files. At the end of the files, if a receiver is open when that time is over, Spruit asks the hub for its newest event before it goes on ([decision 0192](../decisions/0192-the-reader-asks-the-hub-if-a-check-brings-nothing.md)). After Capture has stalled, Spruit is to ask the hub for its newest event, and to try a second receiver if that event is a later one. If the second receiver also brings nothing within its answer time, and the files still hold no later event after the last listing, a gap item says that events may be missing. As long as the hub gives no useful answer, the reader waits, and a new file can end the wait ([decision 0187](../decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)).
- **After the switch,** that code stays on the hub, even if it falls so far behind that the hub drops events. Spruit's reader can go back to the files.
- **Property types:** a program that also reads an event's properties has to allow for the types that Capture changes. Spruit is to show most of them alike from both sources, [with the exceptions that the sketch names](api.md#what-an-event-holds).

## Run a service that goes on where it stopped

The program handles every partition of the hub, saves its place after what it has handled, and goes on from there after a restart. This is what Microsoft's [Event Processor](https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load) is made for.

Both sides give each event at least once. The consumer group `order-reports` exists already. On Microsoft's side, so does the container for the checkpoints. On Spruit's side, `store` is a lasting store that the program has opened.

### C# version of the service

With the Azure SDK, after Microsoft's [quickstart](https://learn.microsoft.com/azure/event-hubs/event-hubs-dotnet-standard-getstarted-send):

```csharp
static async Task RunAsync(TokenCredential credential, CancellationToken stop)
{
    var checkpoints = new BlobContainerClient(new Uri("https://example.blob.core.windows.net/order-reports"), credential);
    var processor = new EventProcessorClient(
        checkpoints, "order-reports", "example.servicebus.windows.net", "orders", credential);

    processor.PartitionInitializingAsync += args =>
    {
        args.DefaultStartingPosition = EventPosition.Earliest;   // without a checkpoint
        return Task.CompletedTask;
    };
    processor.ProcessEventAsync += async args =>
    {
        if (args.HasEvent)
        {
            await HandleAsync(args.Data.SequenceNumber, args.Data.EventBody.ToMemory(), args.CancellationToken);
            await args.UpdateCheckpointAsync(args.CancellationToken);
        }
    };
    processor.ProcessErrorAsync += args =>
    {
        Log(args.PartitionId, args.Exception);
        return Task.CompletedTask;
    };

    await processor.StartProcessingAsync(stop);
    try
    {
        await Task.Delay(Timeout.Infinite, stop);
    }
    catch (OperationCanceledException)
    {
        // The program was asked to stop.
    }
    await processor.StopProcessingAsync(CancellationToken.None);
}
```

With Spruit:

```csharp
var settings = new EventHubSettings(
    "example.servicebus.windows.net",
    "orders",
    Files.Capture(new Uri("https://example.blob.core.windows.net/orders-capture")))
{
    ConsumerGroup = "order-reports",
    ReadFrom = ReadFrom.FilesFirst(acceptedLag: TimeSpan.FromMinutes(1)),
};

await using var hub = new EventHub(settings, credential);

var plan = new ReadPlan<EventHubsEvent>
{
    Source = hub.EachPartition(),
    FirstStart = Start.EarliestAvailable,
    OnGap = Gaps.Stop,
    Progress = Progress.In(store),
};

await plan.RunAsync(async (batch, token) =>
{
    foreach (EventHubsEvent e in batch)
    {
        await HandleAsync(e.SequenceNumber, e.Body, token);
    }
}, stop);
```

### F# version of the service

With the Azure SDK:

```fsharp
let runService (credential: TokenCredential) (stop: CancellationToken) =
    task {
        let checkpoints = BlobContainerClient(Uri "https://example.blob.core.windows.net/order-reports", credential)

        let processor =
            EventProcessorClient(checkpoints, "order-reports", "example.servicebus.windows.net", "orders", credential)

        processor.add_PartitionInitializingAsync (fun args ->
            args.DefaultStartingPosition <- EventPosition.Earliest // without a checkpoint
            Task.CompletedTask)

        processor.add_ProcessEventAsync (fun args ->
            task {
                if args.HasEvent then
                    do! handle args.Data.SequenceNumber (args.Data.EventBody.ToMemory()) args.CancellationToken
                    do! args.UpdateCheckpointAsync args.CancellationToken
            })

        processor.add_ProcessErrorAsync (fun args ->
            log args.PartitionId args.Exception
            Task.CompletedTask)

        do! processor.StartProcessingAsync stop

        try
            do! Task.Delay(Timeout.Infinite, stop)
        with :? OperationCanceledException ->
            () // The program was asked to stop.

        do! processor.StopProcessingAsync CancellationToken.None
    }
```

With Spruit:

```fsharp
let runService (hub: EventHub) store stop =
    { Source = hub |> EventHub.eachPartition
      FirstStart = Start.EarliestAvailable
      OnGap = Gaps.stop
      Progress = Progress.inStore store
      Until = None }
    |> ReadPlan.run
        (fun batch token ->
            task {
                for e in batch do
                    do! handle e.SequenceNumber e.Body token

                return Ok()
            })
        stop
```

### Rust version of the service

With the Azure SDK, after the example in Microsoft's [crate for the checkpoint store](https://docs.rs/azure_messaging_eventhubs_checkpointstore_blob/latest/azure_messaging_eventhubs_checkpointstore_blob/):

```rust
async fn run(credential: Arc<dyn TokenCredential>, stop: impl Future<Output = ()>) -> Result<(), Error> {
    let container = Url::parse("https://example.blob.core.windows.net/order-reports")?;
    let checkpoints = BlobCheckpointStore::new(BlobContainerClient::new(container, Some(credential.clone()), None)?);
    let client = ConsumerClient::builder()
        .with_consumer_group("order-reports".into())
        .open("example.servicebus.windows.net", "orders".into(), credential)
        .await?;
    let earliest = StartPosition { location: StartLocation::Earliest, inclusive: false };
    let processor = EventProcessor::builder()
        .with_start_positions(StartPositions { default: earliest, ..Default::default() })
        .build(client, checkpoints)
        .await?;

    // Each partition that this instance gets is read beside the others.
    let partitions = stream::try_unfold(&processor, async |processor| {
        Ok::<_, Error>(Some((processor.next_partition_client().await?, processor)))
    });
    let result = tokio::select! {
        result = processor.run() => result.map_err(Error::from),
        result = partitions.try_for_each_concurrent(None, read) => result,
        () = stop => Ok(()),
    };
    let stopped = processor.shutdown().await;
    result?;
    Ok(stopped?)
}

async fn read(partition: Arc<PartitionClient>) -> Result<(), Error> {
    let mut events = partition.stream_events();
    while let Some(event) = events.next().await {
        let event = match event {
            Ok(event) => event,
            // Another instance has this partition now, or the processor stops.
            Err(e) if matches!(e.kind, ErrorKind::ConsumerDisconnected(_)) => break,
            Err(e) => return Err(e.into()),
        };
        let number = event.sequence_number().ok_or("no sequence number")?;
        handle(number, event.event_data().body().unwrap_or_default()).await?;
        partition.update_checkpoint(&event).await?;
    }
    Ok(())
}
```

With Spruit:

```rust
let settings = EventHubSettings::new(
    "example.servicebus.windows.net",
    "orders",
    Files::capture("https://example.blob.core.windows.net/orders-capture")?,
)?
.consumer_group("order-reports")?
.read_from(ReadFrom::FilesFirst { accepted_lag: Duration::from_secs(60) });
let hub = EventHub::new(settings, credential)?;

let plan = ReadPlan {
    source: hub.each_partition(),
    first_start: Start::EarliestAvailable,
    on_gap: gaps::stop,
    progress: Progress::In(&store),
    until: None,
};

plan.run(stop, |batch| async move {
    for event in batch.events() {
        handle(event.sequence_number(), event.body().unwrap_or_default()).await?;
    }
    Ok(())
})
.await?;
```

### What differs in the service

- **Several instances:** Microsoft's processor shares the partitions among all running copies of the program, today. Spruit's plan above runs in one process. To share the work, replace `Progress.In(store)` with `Progress.Shared(coordinator)`. The coordinator, planned for stage 4, hands out groups of partitions. A group can be a single partition.
- **Which events:** Microsoft's processor reads what the hub still holds. Spruit's plan also reads what only the files hold.
- **How often the place is saved:** Microsoft's side saves after every event here, which keeps the code short. Microsoft [points out](https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load) that each save writes to the store, which costs time and money. Spruit's side saves after each batch, and once before the first event of a partition that has no checkpoint yet. After a failure, up to a whole batch of each partition comes again.
- **If the handler fails:** Microsoft's processor for .NET [does not handle the exception](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.eventprocessorclient.processeventasync). On most hosts that partition starts again from its last checkpoint, and on some the process ends. So its documentation asks for a `try` in the handler, which is left out here. In the Rust code above, the whole service ends. In Spruit, [the whole run ends with that error](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md), and it also ends at a gap or if a save is not known to be stored.
- **When the program is asked to stop,** the code on Microsoft's side can leave off in the middle of an event, which then comes again. Spruit gives the program a set time to finish its batch, and saves it. When that time runs out, Spruit cancels the token in .NET and waits for the handler to return, and in Rust it drops the handler. The batch then comes again, unless its save had reached the store.
- **Not settled for Spruit:** how it learns [which partitions a hub has](https://github.com/pcshrosbree/spruit/issues/145), which stores for checkpoints there will be, and in which stage plans come.
