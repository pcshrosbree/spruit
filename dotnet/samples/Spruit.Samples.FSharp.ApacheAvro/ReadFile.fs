/// Reads one Capture file with Apache's Avro library.
module internal Spruit.Samples.FSharp.ApacheAvro.ReadFile

// <print-events>
open System
open System.Collections.Generic
open Avro.File
open Avro.Generic

let printEvents (path: string) =
    use stream = System.IO.File.OpenRead path
    use file = DataFileReader<GenericRecord>.OpenReader stream

    for record in file.NextEntries do
        let number = record["SequenceNumber"] :?> int64
        // The time with its milliseconds is among the system properties. EnqueuedTimeUtc is a text, here with whole seconds.
        let system = record["SystemProperties"] :?> IDictionary<string, obj>

        let enqueued =
            DateTimeOffset.FromUnixTimeMilliseconds(system["x-opt-enqueued-time"] :?> int64)

        printfn $"{number} {enqueued:O}"
// </print-events>
