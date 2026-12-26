module Spruit.Samples.FSharp.Handler.Tests.HighestReadingsTests

// <test-your-handler>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/test-your-handler.html
open System
open System.IO
open System.Text.Json
open Spruit.EventHubs
open Swensen.Unquote
open Xunit

/// The handler: it keeps the highest temperature of each sensor.
let keepHighest (highest: Map<string, float>) (found: EventHubsEvent) =
    // A heartbeat has an empty body, or none.
    if found.Body.IsEmpty then
        highest
    else
        use body = JsonDocument.Parse found.Body
        let sensor = nonNull (body.RootElement.GetProperty("sensor").GetString())
        let celsius = body.RootElement.GetProperty("celsius").GetDouble()

        match highest.TryFind sensor with
        | Some known when known >= celsius -> highest
        | _ -> highest.Add(sensor, celsius)

[<Fact>]
let ``the highest temperature of each sensor is kept`` () =
    let path = Path.Combine(AppContext.BaseDirectory, "readings.avro")
    let highest = CaptureFile.ReadEventsFromFile path |> Seq.fold keepHighest Map.empty

    test <@ highest = Map [ "north", 22.0; "south", 19.25 ] @>
// </test-your-handler>
