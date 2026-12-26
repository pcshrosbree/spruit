/// Runs one sample by its name: dotnet run --framework net10.0 -- read-file PATH
module internal Spruit.Samples.FSharp.Program

let private samples: Map<string, string -> unit> =
    Map
        [
            "read-file", ReadFile.printEvents
            "read-json-bodies", ReadJsonBodies.printBodies
            "read-properties", ReadProperties.printProperties
            "keep-good-events", KeepGoodEvents.printGoodEvents
            "tell-errors-apart", TellErrorsApart.printWhatHelps
        ]

[<EntryPoint>]
let main (args: string array) : int =
    match args with
    | [| name; path |] when samples.ContainsKey name ->
        samples[name] path
        0
    | _ ->
        let names = samples.Keys |> String.concat ", "
        eprintfn $"Give the name of a sample and the path of a Capture file. Samples: {names}"
        2
