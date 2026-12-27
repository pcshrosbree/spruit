# Read in an asynchronous program

> *Reading a file waits for the disk. An asynchronous program must not wait with it. In .NET, Spruit has an asynchronous call for that. In Rust, the program does the reading on another thread.*

<!-- markdownlint-disable MD024 -->

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples/ReadAsynchronously.cs#read-asynchronously)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadAsynchronously.fs#read-asynchronously)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/examples/read_on_another_thread.rs#read-on-another-thread)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples/ReadAsynchronously.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadAsynchronously.fs), [Rust](../../../../rust/crates/spruit-eventhubs/examples/read_on_another_thread.rs). The Rust function has to run inside a [tokio](https://tokio.rs/) runtime, as `main` in the whole file shows, and needs tokio's feature `rt`. Spruit itself doesn't need tokio to read a file.

The two libraries differ here. .NET has an asynchronous call for a file on a disk, `ReadEventsFromFileAsync`. Rust has none, so the program itself puts the reading on another thread.

| | .NET | Rust |
| --- | --- | --- |
| Who waits for the disk | A thread of Spruit's own, one for each loop | The thread of `spawn_blocking`, with the opening and the whole loop |
| Where blocks are decoded | On the thread the loop runs on after any wait for the disk | On the same other thread |
| How the caller stops it | A `CancellationToken`. The loop doesn't wait for the disk any longer, and throws an `OperationCanceledException` | A flag of your own. The loop looks at it before it reads a block, and nothing interrupts a wait for the disk |
| A limit on time | Five minutes for each step of the disk, such as opening the file or one read. Then the loop throws a `TimeoutException`. If closing takes too long, or you cancel while it closes, the loop ends as it would have. The file may still be open. Another overload takes another limit, or none | None |
| To await something for each event | Await it in the loop | Send the blocks through a channel, as below |

- **In .NET, decoding still keeps a thread busy,** for one block at a time. In a program with a window, or if the blocks are large, run the whole loop in `Task.Run`: the `await foreach`, or in F# the `while!`.
- **In .NET, some events can still come after a stop:** the rest of a block that has been read. If your program has to stop between two events, look at the token in the loop too, and pass it to what you await there.
- **In .NET, the enumerator has to be disposed,** or its thread and the open file stay. `await foreach` does that, and so does `use` in F#. If you manage the enumerator yourself, await `DisposeAsync` in a `finally` block, also after a stop.
- **In .NET, a step that hangs can stay behind** when the loop has ended. It keeps its thread, and the file if that is open, until the system gives it back. While 16 or more loops of the process have left something behind, a new one fails with a `TooManyPendingReadsException`, also for a file on another disk.
- **In Rust, `open` already reads,** so it is on the other thread too. tokio can't end a closure in `spawn_blocking` that has begun, so the loop needs the flag.
- **In Rust, a channel lets you await something for each event.** Send the blocks, which own their memory, through a bounded channel, and take them out in the asynchronous part while the reading goes on. Use a way to send that waits while the channel is full. If the asynchronous part ends early, drop the receiver: the send then fails, and the loop has to end there. Otherwise the reader can hang when the channel fills.

The whole .NET programs ask for a stop after a minute. In Rust, the program shows where the flag goes, and sets it nowhere.

## Run it

From the root of the repository:

# [C#](#tab/csharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples --framework net10.0 -- read-asynchronously testdata/samples/readings.avro
```

# [F#](#tab/fsharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples.FSharp --framework net10.0 -- read-asynchronously testdata/samples/readings.avro
```

# [Rust](#tab/rust)

```sh
cargo run --manifest-path rust/Cargo.toml -p spruit-eventhubs --example read_on_another_thread -- testdata/samples/readings.avro
```

---

It prints:

[!code-text[](../../../../testdata/samples/expected/read-on-another-thread.txt)]

## Before you use this in production

[From a sample to production](production.md) says what else a program needs.

- **A read that goes on after you have stopped waiting.** If the disk hangs, its thread and the open file stay busy, although your code has moved on. [Limit how many files are read at once](production.md#stopping-load-and-several-copies). In Rust, get an owned permit from a tokio semaphore before `spawn_blocking`, and move it into the closure. The read then counts until it has really ended, also if the caller stops waiting. In .NET, Spruit doesn't tell when such a step has ended. It refuses new reads while 16 or more loops have left one behind, so wait before you try again.
- **A stop that belongs to your program.** The whole .NET programs ask for a stop after a minute. If the read isn't finished then, they normally end with an exception that they don't catch. In Rust, nothing sets the flag. Connect the token or the flag to the way in which your program is told to end, and [check it before each event](production.md#stopping-load-and-several-copies).

**What a run doesn't prove:** it reads a small file from a sound disk. It shows neither a disk that hangs nor a stop.
