/// Reads the bodies of events as JSON.
module internal Spruit.Samples.FSharp.ReadJsonBodies

// <json-bodies>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-json-bodies.html
open System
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
            let sensor = nonNull (body.RootElement.GetProperty("sensor").GetString())
            let celsius = body.RootElement.GetProperty("celsius").GetDouble()

            if not (Double.IsFinite celsius) then // 1e400, for example
                raise (JsonException "no finite temperature")

            printfn $"{found.SequenceNumber} {sensor}: {celsius} degrees"
// </json-bodies>
