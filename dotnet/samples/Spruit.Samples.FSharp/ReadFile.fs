/// Reads one Capture file from a local disk.
module internal Spruit.Samples.FSharp.ReadFile

// <print-events>
open Spruit.EventHubs

let printEvents (path: string) =
    try
        for found in CaptureFile.ReadEventsFromFile path do
            printfn $"{found.SequenceNumber} {found.EnqueuedTime:O}"
    with :? CaptureFormatException as error ->
        // The events before the fault have been printed.
        eprintfn "%s" error.Message
// </print-events>
