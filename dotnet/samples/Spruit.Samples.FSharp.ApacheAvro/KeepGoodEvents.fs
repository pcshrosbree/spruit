/// Keeps the events before the first fault of a damaged file, with Apache's Avro library.
module internal Spruit.Samples.FSharp.ApacheAvro.KeepGoodEvents

// <keep-good-events>
open System
open Avro
open Avro.File
open Avro.Generic

let printGoodEvents (path: string) =
    let good = ResizeArray<GenericRecord>()

    let fault =
        try
            use stream = System.IO.File.OpenRead path
            use file = DataFileReader<GenericRecord>.OpenReader stream

            for record in file.NextEntries do
                good.Add record

            None
        with :? AvroException as error ->
            Some error

    printfn $"{good.Count} good events"

    match fault with
    | Some error ->
        Environment.ExitCode <- 1 // Events are missing.
        // The message goes on with a stack trace.
        let message = error.Message.Split(Environment.NewLine)[0]
        printfn $"fault: {message}"

        if good.Count > 0 then
            let last = good[good.Count - 1]["SequenceNumber"]
            printfn $"last good event: {last}"
    | None -> ()
// </keep-good-events>
