using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class ReadOnAnotherThread
{
    internal static async Task RunAsync(string path, CancellationToken stop)
    {
#pragma warning disable CA1849 // Writing one line to the console holds nothing up here.
        #region read-on-another-thread
        // The whole loop runs on another thread. The call alone would read nothing there.
        Task<int> reading = Task.Run(
            () =>
            {
                int events = 0;
                foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(path))
                {
                    // The program can stop between two events, but not while it waits for the disk.
                    stop.ThrowIfCancellationRequested();
                    events++;
                }
                return events;
            },
            stop
        );

        int count = await reading.ConfigureAwait(false);
        Console.WriteLine($"{count} events");
        #endregion
#pragma warning restore CA1849
    }
}
