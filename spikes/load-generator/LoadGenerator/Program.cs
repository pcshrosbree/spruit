// Sends a seeded run of events to one partition of a hub, and writes a manifest of what it sent. ../README.md says how to
// use it. Exit codes: 0 every event was sent, 1 the run did not complete, or could not be checked or recorded, 2 the
// command line or a setting was refused, and nothing was sent.

using Azure.Messaging.EventHubs.Producer;
using Spruit.Spikes.LoadGenerator;

if (args.Length == 0)
{
    await Console.Error.WriteLineAsync(LoadCommand.Usage);
    return 2;
}
try
{
    return await LoadCommand.RunAsync(
        args,
        Environment.GetEnvironmentVariable,
        (host, hub, credential) => new EventHubProducerClient(host, hub, credential),
        TimeProvider.System
    );
}
catch (UsageException e)
{
    await Console.Error.WriteLineAsync(e.Message);
    return 2;
}
