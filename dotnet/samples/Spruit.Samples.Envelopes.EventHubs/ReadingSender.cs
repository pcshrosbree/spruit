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
