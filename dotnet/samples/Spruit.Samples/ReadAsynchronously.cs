using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class ReadAsynchronously
{
    internal static async Task RunAsync(string path, CancellationToken stop)
    {
#pragma warning disable CA1849 // Writing one line to the console holds nothing up here.
        #region read-asynchronously
        // Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-on-another-thread.html
        int events = 0;
        await foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFileAsync(path, stop).ConfigureAwait(false))
        {
            // The program can await something for each event here.
            events++;
        }

        Console.WriteLine($"{events} events");
        #endregion
#pragma warning restore CA1849
    }
}
