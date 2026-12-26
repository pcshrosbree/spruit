/// Runs one sample by its name: dotnet run --framework net10.0 -- read-file PATH
module internal Spruit.Samples.FSharp.Program

open System
open System.Threading
open System.Threading.Tasks

let private plain (sample: string -> unit) (path: string) (_: CancellationToken) : Task<unit> = task { sample path }

let private samples: Map<string, string -> CancellationToken -> Task<unit>> =
    Map
        [
            "read-file", plain ReadFile.printEvents
            "read-json-bodies", plain ReadJsonBodies.printBodies
            "read-properties", plain ReadProperties.printProperties
            "keep-good-events", plain KeepGoodEvents.printGoodEvents
            "read-asynchronously", ReadAsynchronously.printCount
            "tell-errors-apart", plain TellErrorsApart.printWhatHelps
        ]

[<EntryPoint>]
let main (args: string array) : int =
    match args with
    | [| name; path |] when samples.ContainsKey name ->
        use limit =
            new CancellationTokenSource(TimeSpan.FromMinutes 1.0, TimeProvider.System)

        (samples[name] path limit.Token).GetAwaiter().GetResult()
        // A sample that could not do its whole task has set it.
        Environment.ExitCode
    | _ ->
        let names = samples.Keys |> String.concat ", "
        eprintfn $"Give the name of a sample and the path of a Capture file. Samples: {names}"
        2
