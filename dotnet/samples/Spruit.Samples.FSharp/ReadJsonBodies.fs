/// Reads the bodies of events as JSON.
module internal Spruit.Samples.FSharp.ReadJsonBodies

// <json-bodies>
open System.Text.Json
open Spruit.EventHubs

let printBodies (path: string) =
    for found in CaptureFile.ReadEventsFromFile path do
        if not found.HasBody then
            printfn $"{found.SequenceNumber} no body"
        elif found.Body.IsEmpty then
            printfn $"{found.SequenceNumber} an empty body"
        else
            use body = JsonDocument.Parse found.Body
            let sensor = body.RootElement.GetProperty("sensor").GetString()
            let celsius = body.RootElement.GetProperty("celsius").GetDouble()
            printfn $"{found.SequenceNumber} {sensor}: {celsius} degrees"
// </json-bodies>
