// Reads one Capture file that the program holds in memory: dotnet run --framework net10.0 -- PATH

#region print-events
using Spruit.EventHubs;

try
{
    foreach (EventHubsEvent found in CaptureFile.ReadEvents(File.ReadAllBytes(args[0])))
    {
        Console.WriteLine($"{found.SequenceNumber} {found.EnqueuedTime:O}");
    }
}
catch (CaptureFormatException error)
{
    // The events before the fault have been printed.
    Console.Error.WriteLine(error.Message);
}
#endregion
