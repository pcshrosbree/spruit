# Read in an asynchronous program

> *Reading a file waits for the disk, and decoding keeps a thread busy. This program does both on another thread, so that the asynchronous part stays free.*

<!-- markdownlint-disable MD024 -->

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples/ReadOnAnotherThread.cs#read-on-another-thread)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadOnAnotherThread.fs#read-on-another-thread)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/examples/read_on_another_thread.rs#read-on-another-thread)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples/ReadOnAnotherThread.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadOnAnotherThread.fs), [Rust](../../../../rust/crates/spruit-eventhubs/examples/read_on_another_thread.rs). The Rust function has to run inside a [tokio](https://tokio.rs/) runtime, as `main` in the whole file shows, and needs tokio's feature `rt`. Spruit itself doesn't need tokio to read a file.

- **The whole loop is on the other thread.** In .NET, `ReadEventsFromFile` alone reads nothing: the file is opened when the loop begins. In Rust, `open` already reads, so it is in there too.
- **The caller can stop it, but only between two steps.** In .NET, `stop` is the caller's `CancellationToken`, and the loop looks at it before it counts an event. The whole .NET programs cancel it after a minute. In Rust, `stop` is a flag, because tokio can't end a closure in `spawn_blocking` that has begun. The loop looks at it before it counts a block, and another task of your program can set it. Nothing interrupts a wait for the disk, so a slow network drive can hold the thread for longer. A stop that comes after the last step is not noticed, and the count comes out.
- **An error comes out where the program waits for the result.** That holds for a damaged file, and also for a stop. The count is then lost.
- **It suits work that needs no waiting of its own.** If you want to await something for each event, let the other thread put the events into a bounded channel (in Rust, the blocks, which own their memory), and take them out in the asynchronous part while the reading goes on. Use a way to put them in that waits while the channel is full. If the asynchronous part ends early, end that wait too, or the reading hangs: cancel the write in .NET, or drop the receiver in Rust.

## Run it

From the root of the repository:

# [C#](#tab/csharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples --framework net10.0 -- read-on-another-thread testdata/samples/readings.avro
```

# [F#](#tab/fsharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples.FSharp --framework net10.0 -- read-on-another-thread testdata/samples/readings.avro
```

# [Rust](#tab/rust)

```sh
cargo run --manifest-path rust/Cargo.toml -p spruit-eventhubs --example read_on_another_thread -- testdata/samples/readings.avro
```

---

It prints:

[!code-text[](../../../../testdata/samples/expected/read-on-another-thread.txt)]
