using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class ReadFile
{
    #region print-events
    internal static void Run(string path)
    {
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
        }
    }
    #endregion
}
