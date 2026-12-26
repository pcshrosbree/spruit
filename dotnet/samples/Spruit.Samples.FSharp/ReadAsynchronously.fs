/// Reads one Capture file in an asynchronous program.
module internal Spruit.Samples.FSharp.ReadAsynchronously

// <read-asynchronously>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-on-another-thread.html
open System.Threading
open System.Threading.Tasks
open Spruit.EventHubs

let printCount (path: string) (stop: CancellationToken) : Task<unit> =
    task {
        use found = CaptureFile.ReadEventsFromFileAsync(path, stop).GetAsyncEnumerator()
        let mutable events = 0

        while! found.MoveNextAsync() do
            // The event is found.Current. The program can await something for it here.
            events <- events + 1

        printfn $"{events} events"
    }
// </read-asynchronously>
