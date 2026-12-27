/// Tells a damaged file from a sound one that Spruit does not read, and both from a fault of the disk.
module internal Spruit.Samples.FSharp.TellErrorsApart

// <tell-errors-apart>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/tell-errors-apart.html
open System
open System.IO
open Spruit.EventHubs

let printWhatHelps (path: string) =
    try
        printfn $"{Seq.length (CaptureFile.ReadEventsFromFile path)} events"
    with
    | :? CaptureFormatException as error ->
        match error.Error with
        | CaptureError.LimitExceeded ->
            printfn $"over a limit: {error.Limit}, {error.LimitValue}"
            printfn "The file can be sound. Spruit does not read it."
        | CaptureError.BadMagic
        | CaptureError.UnexpectedSchema
        | CaptureError.UnsupportedCodec ->
            printfn $"not a kind of file that Spruit reads: {error.Error}"
            printfn "Look at where the file comes from. It can be sound."
        | CaptureError.SequenceNumberNotRising
        | CaptureError.EnqueuedTimeUnusable
        | CaptureError.OffsetUnusable ->
            printfn $"an event that Spruit cannot use: {error.Error}"
            printfn "Look at where the file comes from. The events before this one are good."
        // Every other kind means damage today. A later version of Spruit can add kinds that don't.
        | _ ->
            printfn $"damaged: {error.Error}"
            printfn "Get another copy. The same bytes fail again."

        Environment.ExitCode <- 1
    | :? IOException
    | :? UnauthorizedAccessException as error ->
        printfn $"the disk or the path: {error.GetType().Name}"
        printfn "Look at the path and the rights. Another try can succeed."
        Environment.ExitCode <- 1
// </tell-errors-apart>
