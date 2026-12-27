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
/// The map has one entry for each name, and the sender chooses the names.
let keepHighest (highest: Map<string, float>) (found: EventHubsEvent) =
    // A heartbeat has an empty body, or none.
    if found.Body.IsEmpty then
        highest
    else
        use body = JsonDocument.Parse found.Body
        let sensor = nonNull (body.RootElement.GetProperty("sensor").GetString())
        let celsius = body.RootElement.GetProperty("celsius").GetDouble()

        if not (Double.IsFinite celsius) then // 1e400, for example, would stay the highest for good
            raise (JsonException "no finite temperature")

        match highest.TryFind sensor with
        | Some known when known >= celsius -> highest
        | _ -> highest.Add(sensor, celsius)

[<Fact>]
let ``the highest temperature of each sensor is kept`` () =
    let path = Path.Combine(AppContext.BaseDirectory, "readings.avro")
    let highest = CaptureFile.ReadEventsFromFile path |> Seq.fold keepHighest Map.empty

    test <@ highest = Map [ "north", 22.0; "south", 19.25 ] @>
// </test-your-handler>

/// What the page says of the handler, and does not show.
[<Fact>]
let ``a temperature that is not finite is refused`` () =
    // The file holds the bodies as they are, so a value of the same length can take the place of another.
    let file =
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "readings.avro"))

    let old, changed = ": 21.5"B, ":1e400"B
    let at = file.AsSpan().IndexOf(ReadOnlySpan old)
    test <@ at > 0 @>
    changed.CopyTo(file, at)
    let found = CaptureFile.ReadEvents(ReadOnlyMemory file) |> Seq.head

    let error =
        Assert.Throws<JsonException>(fun () -> keepHighest Map.empty found |> ignore)

    test <@ error.Message = "no finite temperature" @>
