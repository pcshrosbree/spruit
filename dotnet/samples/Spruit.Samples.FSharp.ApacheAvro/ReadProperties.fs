/// Reads the properties of events with Apache's Avro library.
module internal Spruit.Samples.FSharp.ApacheAvro.ReadProperties

// <properties>
open System.Collections.Generic
open Avro.File
open Avro.Generic

let printProperties (path: string) =
    use stream = System.IO.File.OpenRead path
    use file = DataFileReader<GenericRecord>.OpenReader stream

    for record in file.NextEntries do
        // Fields of the message are among the system properties, by the names that AMQP gives them.
        let system = record["SystemProperties"] :?> IDictionary<string, obj>

        let field (name: string) =
            match system.TryGetValue name with
            | true, (:? string as text) -> text
            | _ -> "-"

        printfn $"""{record["SequenceNumber"]} id: {field "message-id"}, content type: {field "content-type"}"""

        let properties = record["Properties"] :?> IDictionary<string, obj | null>

        for property in properties do
            let shown =
                match property.Value with
                | :? int64 as number -> $"(Long): {number}"
                | :? double as number -> $"(Double): {number}"
                | :? string as text -> $"(String): {text}"
                | :? (byte array) as bytes -> $"(Bytes): {bytes.Length} bytes"
                | null -> "(Null): null"
                | other -> $"({other.GetType().Name})"

            printfn $"  {property.Key} {shown}"

        match properties.TryGetValue "battery" with
        | true, (:? double as charge) -> printfn $"  the battery is {charge:P0} full"
        | _ -> ()
// </properties>
