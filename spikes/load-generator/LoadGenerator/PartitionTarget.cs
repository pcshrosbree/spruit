using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;

namespace Spruit.Spikes.LoadGenerator;

/// <summary>The SDK's producer as a <see cref="ILoadTarget"/> for one partition.</summary>
internal sealed class PartitionTarget(EventHubProducerClient producer, string partition) : ILoadTarget
{
    public async Task<ILoadBatch> CreateBatchAsync(CancellationToken cancellationToken) =>
        new Batch(
            producer,
            await producer.CreateBatchAsync(new CreateBatchOptions { PartitionId = partition }, cancellationToken)
        );

    public async Task<long> LastSequenceAsync(CancellationToken cancellationToken) =>
        (await producer.GetPartitionPropertiesAsync(partition, cancellationToken)).LastEnqueuedSequenceNumber;

    private sealed class Batch(EventHubProducerClient producer, EventDataBatch batch) : ILoadBatch
    {
        public int Count => batch.Count;

        public bool TryAdd(GeneratedEvent generated)
        {
            ArgumentNullException.ThrowIfNull(generated);
            if (generated.Body.Length < EventGenerator.SmallestBodyBytes)
            {
                throw new ArgumentException(
                    $"an event needs a body of at least {EventGenerator.SmallestBodyBytes} bytes",
                    nameof(generated)
                );
            }
            var data = new EventData(generated.Body);
            foreach (KeyValuePair<string, object> property in generated.Properties)
            {
                data.Properties[property.Key] = property.Value;
            }
            return batch.TryAdd(data);
        }

        public Task SendAsync(CancellationToken cancellationToken) => producer.SendAsync(batch, cancellationToken);

        public void Dispose() => batch.Dispose();
    }
}
