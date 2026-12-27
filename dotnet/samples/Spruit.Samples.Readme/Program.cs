using Spruit.EventHubs;

// If Spruit finds a fault in the file, the loop throws a CaptureFormatException.
// The events that it could read before are printed already.
foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(args[0]))
{
    Console.WriteLine($"{found.SequenceNumber} {found.EnqueuedTime:O}");
}
