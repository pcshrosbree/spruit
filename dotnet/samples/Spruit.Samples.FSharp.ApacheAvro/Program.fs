/// Runs one sample by its name: dotnet run --framework net10.0 -- read-file PATH
module internal Spruit.Samples.FSharp.ApacheAvro.Program

let private samples: Map<string, string -> unit> =
    Map
        [
            "read-file", ReadFile.printEvents
            "read-properties", ReadProperties.printProperties
            "keep-good-events", KeepGoodEvents.printGoodEvents
        ]

[<EntryPoint>]
let main (args: string array) : int =
    match args with
    | [| name; path |] when samples.ContainsKey name ->
        samples[name] path
        // A sample that could not do its whole task has set it.
        System.Environment.ExitCode
    | _ ->
        let names = samples.Keys |> String.concat ", "
        eprintfn $"Give the name of a sample and the path of a Capture file. Samples: {names}"
        2
