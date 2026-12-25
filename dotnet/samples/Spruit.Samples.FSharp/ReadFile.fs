/// Reads one Capture file that the program holds in memory.
module internal Spruit.Samples.FSharp.ReadFile

// <print-events>
open System
open System.IO
open Spruit.EventHubs

let printEvents (path: string) =
    try
        for found in CaptureFile.ReadEvents(ReadOnlyMemory(File.ReadAllBytes path)) do
            printfn $"{found.SequenceNumber} {found.EnqueuedTime:O}"
    with :? CaptureFormatException as error ->
        // The events before the fault have been printed.
        eprintfn "%s" error.Message
// </print-events>
