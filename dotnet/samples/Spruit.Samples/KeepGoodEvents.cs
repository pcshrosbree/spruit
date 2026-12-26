using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class KeepGoodEvents
{
    internal static void Run(string path)
    {
        #region keep-good-events
        // Not ToList(): it would throw at the fault, and the good events would be lost with it.
        List<EventHubsEvent> good = [];
        CaptureFormatException? fault = null;
        try
        {
            foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(path))
            {
                good.Add(found);
            }
        }
        catch (CaptureFormatException error)
        {
            fault = error;
        }

        Console.WriteLine($"{good.Count} good events");
        if (fault is not null)
        {
            Console.WriteLine($"fault: {fault.Error}");
            if (fault.LastSequenceNumber is long last)
            {
                Console.WriteLine($"last good event: {last}");
            }
        }
        #endregion
    }
}
