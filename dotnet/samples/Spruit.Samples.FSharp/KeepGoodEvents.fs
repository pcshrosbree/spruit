/// Keeps the events before the first fault of a damaged file, and reports the fault.
module internal Spruit.Samples.FSharp.KeepGoodEvents

// <keep-good-events>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/keep-good-events.html
open System
open Spruit.EventHubs

let printGoodEvents (path: string) =
    // Not Seq.toList: it would throw at the fault, and the good events would be lost with it.
    let good = ResizeArray<EventHubsEvent>()

    let fault =
        try
            for found in CaptureFile.ReadEventsFromFile path do
                good.Add found

            None
        with :? CaptureFormatException as error ->
            Some error

    printfn $"{good.Count} good events"

    match fault with
    | Some error ->
        Environment.ExitCode <- 1 // Events are missing.
        printfn $"fault: {error.Error}"

        if error.LastSequenceNumber.HasValue then
            printfn $"last good event: {error.LastSequenceNumber}"
    | None -> ()
// </keep-good-events>
