/// Reads the properties of events, with their types, and the fields of the message.
module internal Spruit.Samples.FSharp.ReadProperties

// <properties>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-properties.html
open Spruit.EventHubs

let printProperties (path: string) =
    for found in CaptureFile.ReadEventsFromFile path do
        // Fields of the message have a name and a type of their own. One that the sender left out is null.
        let id = found.Fields.MessageId |> Option.ofObj |> Option.defaultValue "-"

        let contentType =
            found.Fields.ContentType |> Option.ofObj |> Option.defaultValue "-"

        printfn $"{found.SequenceNumber} id: {id}, content type: {contentType}"

        // The sender's own properties: each value knows its type.
        for property in found.Properties do
            printfn $"  {property.Key} ({property.Value.Kind}): {property.Value}"

        // One property, if the event has it and it is a double.
        match found.Properties.TryGetValue "battery" with
        | true, battery ->
            match battery.TryGetDouble() with
            | true, charge -> printfn $"  the battery is {charge:P0} full"
            | _ -> ()
        | _ -> ()
// </properties>
