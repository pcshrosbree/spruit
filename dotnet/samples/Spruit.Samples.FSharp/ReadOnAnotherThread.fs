/// Reads one Capture file in an asynchronous program, on another thread.
module internal Spruit.Samples.FSharp.ReadOnAnotherThread

// <read-on-another-thread>
open System.Threading
open System.Threading.Tasks
open Spruit.EventHubs

let printCount (path: string) (stop: CancellationToken) : Task<unit> =
    task {
        // The whole loop runs on another thread. The call alone would read nothing there.
        let! count =
            Task.Run(
                (fun () ->
                    let mutable events = 0

                    for _ in CaptureFile.ReadEventsFromFile path do
                        // The program can stop between two events, but not while it waits for the disk.
                        stop.ThrowIfCancellationRequested()
                        events <- events + 1

                    events),
                stop
            )

        printfn $"{count} events"
    }
// </read-on-another-thread>
