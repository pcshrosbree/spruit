using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class ReadFile
{
    internal static void Run(string path)
    {
        #region print-events
        // Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-file.html
        try
        {
            foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(path))
            {
                Console.WriteLine($"{found.SequenceNumber} {found.EnqueuedTime:O}");
            }
        }
        catch (CaptureFormatException error)
        {
            // The events before the fault have been printed.
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
        #endregion
    }
}
