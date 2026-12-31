![Spruit: multiple sources, one continuous stream. Event Hubs Capture and a live feed join into one stream.](https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/social/spruit-linkedin-cover-1128x191.png)

[![CI](https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pcshrosbree/spruit/actions/workflows/ci.yml)
[![Documentation](https://img.shields.io/badge/docs-site-17625A)](https://pcshrosbree.github.io/spruit/)
[![.NET 10 and 11](https://img.shields.io/badge/.NET-10%20%7C%2011-885037?logo=dotnet)](https://github.com/pcshrosbree/spruit/blob/main/docs/decisions/0005-dotnet-sdk-and-targets.md)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-17625A)](#licence)

# Spruit.Envelopes

**Number the events that you send, and know which event you have in your hand when you read: its identifier, its number, and a check value that shows damage to them.**

> **Early development, and not on NuGet yet.** This package makes the fields for events that you send with your own client, and reads them. A first step of the
> check for missing and repeated events is built inside it, but no program can use that yet. No run on Azure has shown yet that Event Hubs Capture keeps these fields unchanged.

Azure gives each event a sequence number, a time and an offset. These alone can't always show whether an event is missing or came twice. If the
sender numbers its events without holes, a reader can see which numbers are missing between those that it had, and which came twice. *Envelopes* are the fields for that: an identifier, a number and a check value,
as properties of the event. They have the form of [CloudEvents](https://cloudevents.io/), so other programs can read them too.

## What you can do with it today

- **Number the events that you send,** with the client that you have. An object counts for each partition, and gives you the properties to set on each event.
  It learns from your own send whether the hub has a batch. If nobody knows, the next events say so, and a reader can tell a number that was never
  confirmed from one that got lost.
- **Know what became of each send:** nothing went out, the hub has it, or nobody knows. The three never look alike.
- **Read the number of an event,** the run to which it belongs, and its type, source and id. Spruit works the check value out again. If it
  doesn't fit the number, the run, the source, the id and the key, Spruit says so and gives no number. Some damage can't show: for example, an event
  that has lost all of Spruit's own fields looks like one that never had a number. The check value doesn't cover the type or the body.
- **Tell four kinds of event apart:** one with a number, another CloudEvent, one whose fields can't be trusted, with the reason, and an ordinary one.
- **Use it with any library.** The package depends on nothing. You give it a small function that looks up a property by its name.
- **Read events from strangers.** Whatever an event holds, the read gives one of the four results and doesn't throw. It looks up 34 names at most, and allocates nothing
  for an event, beside what your function does.

## Try it

Until the first release, build the package from its source. You need the .NET 11 SDK. In an empty folder:

```sh
git clone --depth 1 https://github.com/pcshrosbree/spruit
dotnet new console --output envelopes
dotnet add envelopes reference spruit/dotnet/src/Spruit.Envelopes spruit/dotnet/src/Spruit.EventHubs
```

Put this into `envelopes/Program.cs`. It goes through a Capture file with Spruit's own reader:

```csharp
using Spruit.Envelopes;
using Spruit.EventHubs;

foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(args[0]))
{
    Envelope envelope = Envelope.Read(found, found.Fields.ContentType, Find);

    if (envelope.TryGetNumbered(out NumberedEvent numbered))
    {
        Console.WriteLine($"number {numbered.Number} of run {numbered.Run}");
    }
    else if (envelope.TryGetFailure(out EnvelopeFailure failure))
    {
        Console.WriteLine($"can't tell: {failure}");
    }
    else
    {
        Console.WriteLine("no number");
    }
}

static EnvelopeProperty Find(EventHubsEvent found, string name) =>
    found.FindProperty(name, out PropertyValue value) switch
    {
        PropertyPresence.Absent => EnvelopeProperty.Absent,
        PropertyPresence.Dropped => EnvelopeProperty.NotText,
        _ when value.TryGetString(out string? text) => EnvelopeProperty.FromText(text),
        _ when value.TryGetBytes(out ReadOnlyMemory<byte> bytes) => EnvelopeProperty.FromBytes(bytes),
        _ when value.Kind is PropertyKind.Null => EnvelopeProperty.Absent,
        _ => EnvelopeProperty.NotText,
    };
```

Then run it with a small file of invented events, which came with the source:

```sh
dotnet run --project envelopes -- spruit/testdata/samples/numbered.avro
```

It prints:

```text
number 1 of run 0f8c1b6e5d2a47939e10c4b7a6f3d852
number 2 of run 0f8c1b6e5d2a47939e10c4b7a6f3d852
number 3 of run 0f8c1b6e5d2a47939e10c4b7a6f3d852
no number
can't tell: WrongCheckValue
can't tell: NotText
```

The fourth event is an ordinary one. In the fifth, somebody has changed the source on the way. The sixth has the property for the key twice, so Spruit's reader dropped both values.

## Number your events

`EventNumbering` counts for one partition. Your program keeps one for each partition to which it sends, for as long as it runs. The steps for each batch:

1. **Begin** one of your client's batches for that partition, and one of Spruit's with `BeginBatch`.
2. **Add** each event with `TryAdd`. You say its type, its source and, if you like, its key. Your function gets the properties, sets them on the event, and adds it to your
   client's batch. If there is no room, discard any event your add function prepared. It may carry a number that another event gets.
   Make a fresh one for the next batch.
3. **Send** with `SendAsync`. Your function sends your client's batch, and may try again as often as it likes.
4. When your program stops, **end the run** with `EndRunAsync`. A reader that gets the closing event can check for gaps in its run.

This class does so with `Azure.Messaging.EventHubs`. It gets the client that your program has, and it sends to one partition:

```csharp
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Spruit.Envelopes;

namespace Readings;

/// <summary>What you send. Its id belongs to no other reading of the same source, and stays the same if you send it again.</summary>
internal sealed record Reading(string Id, string Pump, string Json);

/// <summary>Numbers readings and sends them to one partition. Keep one for each partition, for as long as your program runs.</summary>
internal sealed class ReadingSender(EventHubProducerClient producer, string partitionId)
{
    private readonly EventNumbering _numbering = new(partitionId);

    /// <summary>
    /// Sends as many as fit into one batch. They leave the queue once the hub has confirmed them. Wait for the end of one call
    /// before you begin the next, and leave the queue alone until then.
    /// </summary>
    public async Task SendAsync(Queue<Reading> waiting, CancellationToken stop)
    {
        CreateBatchOptions options = new() { PartitionId = _numbering.PartitionId };
        using EventDataBatch hubBatch = await producer.CreateBatchAsync(options, stop).ConfigureAwait(false);
        using NumberedBatch batch = _numbering.BeginBatch();

        int added = 0;
        foreach (Reading reading in waiting)
        {
            try
            {
                if (!TryAdd(batch, hubBatch, reading))
                {
                    break;
                }
            }
            catch (EnvelopeRefusedException) when (added > 0)
            {
                break; // The next call begins with this reading, and throws. So you know which one it is.
            }
            added++;
        }
        if (added == 0 && waiting.Count > 0)
        {
            throw new InvalidOperationException("The first reading in the queue is too large for a batch.");
        }

        // A SendOutcomeUnknownException means that the hub may have these readings. They stay in the queue. If you send them
        // again, the hub can have them twice, each time with the same id.
        await batch
            .SendAsync((producer, hubBatch), static (to, stop) => to.producer.SendAsync(to.hubBatch, stop), stop)
            .ConfigureAwait(false);

        for (; added > 0; added--)
        {
            waiting.Dequeue();
        }
    }

    /// <summary>
    /// Call it after the last send, when your program stops. A reader that gets this event can check for gaps in its run.
    /// After a SendOutcomeUnknownException, the hub may have the closing event, and calling this again sends nothing. If it was
    /// cancelled before the send function was called, you can try again with a fresh token.
    /// </summary>
    public Task<SendOutcome> EndAsync(CancellationToken stop) =>
        _numbering.EndRunAsync(
            (producer, options: new SendEventOptions { PartitionId = _numbering.PartitionId }),
            static (to, closing, stop) =>
            {
                EventData data = new(closing.Body) { ContentType = closing.ContentType };
                Set(data, closing.Envelope);
                return to.producer.SendAsync([data], to.options, stop);
            },
            stop
        );

    private static bool TryAdd(NumberedBatch batch, EventDataBatch hubBatch, Reading reading)
    {
        EventData data = new(reading.Json) { ContentType = "application/json" };
        EnvelopeDetails details = new()
        {
            Type = "com.example.reading",
            Source = "/plant-7/line-2",
            Id = reading.Id,
            PartitionKey = reading.Pump,
            ContentType = data.ContentType,
        };
        return batch.TryAdd(details, data.Properties, (hubBatch, data), static (to, envelope) =>
        {
            Set(to.data, envelope);
            return to.hubBatch.TryAdd(to.data);
        });
    }

    private static void Set(EventData data, WrittenEnvelope envelope)
    {
        foreach ((string name, string text) in envelope)
        {
            data.Properties[name] = text;
        }
    }
}
```

One call sends one batch, so call `SendAsync` for as long as something waits. If a reading can't be sent, for example for an emoji in the name of its pump, those before it go out first. The next call throws, and that reading is the first in the queue. The tests of Spruit run this class with a stand-in for the client, and not against a hub.

| What the send gives | What it means |
| --- | --- |
| `SendOutcome.Confirmed` | Your function ended well: the hub has the events |
| `SendOutcome.NothingSent` | There was nothing to send |
| `OperationCanceledException` | It was cancelled before your function was called. Nothing went out |
| `SendOutcomeUnknownException` | Your function was called and didn't end well. Nobody knows whether the hub has the events. Your own exception is inside. Take every other exception for this one too |

**Spruit can't see these mistakes.** After them, a reader reports losses that never were, or misses real ones:

- **You send without naming the partition, or with a key.** The hub then spreads one run over several partitions. This is the likeliest mistake.
- **Your function ends well although the hub hasn't confirmed the batch,** for example since it catches the exception.
- **Your function for adding answers wrongly,** or you change the batch between two tries.
- **You use one object for two partitions, or a new one for each batch.**
- **You set a property or a content type on the event that you didn't name to `TryAdd`.**
- **You take back what you lent to your send,** such as the client's batch, while that send is still running. After an end that nobody knows, it can be.

An event is refused with `EnvelopeRefusedException` if it couldn't be stored or read later, for example for a key with an emoji. The batch goes on without it.

## Good to know

- **The check value is there for damage. It proves nothing about who sent the event.** Anybody can make a right one. Whoever may send to the hub, and knows the
  name of a run, can make a reader take an honest event for a repeat, or hide a loss. Let only senders that you trust send to a hub on whose numbers you rely.
- **`SendOutcomeUnknownException` prints your own exception with it,** as .NET does with every inner one. If yours can hold something secret, take care where you log it.
- **The sender chose the source, the id, the type and the key.** They can hold line breaks, or anything else. Escape them before you print them.
- **Another CloudEvent isn't checked in full.** Spruit looks whether it has version 1.0 and the other required fields, each once and as text. It
  doesn't look whether, for example, the source is a right URI.
- **A sender can invent as many runs as it likes.** If your program keeps something for each run, set a limit.
- **A number belongs to its run.** A new run counts from 1 again. It is not the hub's sequence number.
- **Text is made when you ask for it, if the event has a field as bytes,** as from a Kafka sender. Each call then makes a new one. If the event has a
  text, you get that same text.
- **Don't change bytes that you have handed over** as long as you use the envelope or what you got from it. They aren't copied.

[The format](https://github.com/pcshrosbree/spruit/blob/main/spec/envelopes.md) has every rule, with
[test data](https://github.com/pcshrosbree/spruit/blob/main/testdata/envelopes/README.md) for other libraries.

## What is coming

- **A check for missing and repeated events,** in [a package of its own](https://github.com/pcshrosbree/spruit/blob/main/docs/decisions/0173-how-a-program-uses-the-check-and-how-it-compares-events.md). It follows the numbers of each run, and reports the losses that it can find.
  It leaves an event out only if it has delivered the same one before in that read, and counts those that it leaves out.

The [roadmap](https://github.com/pcshrosbree/spruit/blob/main/ROADMAP.md#6-an-identifier-and-a-counter-in-each-event) has the order of the parts.

## Help and feedback

- [Documentation](https://pcshrosbree.github.io/spruit/) and [API reference](https://pcshrosbree.github.io/spruit/api/)
- [Questions and faults](https://github.com/pcshrosbree/spruit/issues), and [how to contribute](https://github.com/pcshrosbree/spruit/blob/main/CONTRIBUTING.md)
- [Report a vulnerability in private](https://github.com/pcshrosbree/spruit/blob/main/SECURITY.md)
- [Changes](https://github.com/pcshrosbree/spruit/blob/main/dotnet/CHANGELOG.md)
- For Rust, there is [spruit-envelopes](https://github.com/pcshrosbree/spruit/tree/main/rust/crates/spruit-envelopes).

## Licence

Spruit's .NET packages are licensed under the [MIT licence](https://github.com/pcshrosbree/spruit/blob/main/dotnet/LICENSE).
