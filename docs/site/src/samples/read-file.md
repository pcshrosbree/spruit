# Print the events of a file

> *This program prints the number and the time of each event in a Capture file. If the file is damaged, the events of the blocks before the damage come out first.*

<!-- markdownlint-disable MD024 -->

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples/ReadFile.cs#print-events)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadFile.fs#print-events)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/examples/read_file.rs#print-events)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples/ReadFile.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadFile.fs), [Rust](../../../../rust/crates/spruit-eventhubs/examples/read_file.rs).

- **One block at a time.** Spruit doesn't load the whole file into memory. Your loop gets the events of one block, then Spruit decodes the next.
- **The numbers rise, but not always by one.** Here, 105 and 106 are missing. A missing number alone does not mean that an event was lost.
- **The loop waits for the disk.** An asynchronous program [reads in another way](read-on-another-thread.md).

## Run it

From the root of the repository:

# [C#](#tab/csharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples --framework net10.0 -- read-file testdata/samples/readings.avro
```

# [F#](#tab/fsharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples.FSharp --framework net10.0 -- read-file testdata/samples/readings.avro
```

# [Rust](#tab/rust)

```sh
cargo run --manifest-path rust/Cargo.toml -p spruit-eventhubs --example read_file -- testdata/samples/readings.avro
```

---

It prints:

# [C#](#tab/csharp)

[!code-text[](../../../../testdata/samples/expected/read-file.dotnet.txt)]

# [F#](#tab/fsharp)

[!code-text[](../../../../testdata/samples/expected/read-file.dotnet.txt)]

# [Rust](#tab/rust)

[!code-text[](../../../../testdata/samples/expected/read-file.rust.txt)]

---

## Before you use this in production

The program leaves these out. [From a sample to production](production.md) has more on each, and what else to think of.

- **A decision about damaged files.** At the first fault, the program reports it and ends, so all events from there on are missing. Your program may need to get another copy, or to go on with the next file. See [Keep the good events of a damaged file](keep-good-events.md) and [Tell errors apart](tell-errors-apart.md).
- **A check that the file is complete.** If it was cut off exactly between two blocks, it looks whole, and events are missing without an error. [Compare its length](production.md#faults-and-files) with that of the original before you read it.
- **Other errors.** If the file is missing or the disk fails, the program in .NET ends with an exception that it doesn't catch. In Rust, `print_events` returns that error too. See [Tell errors apart](tell-errors-apart.md).
- **A saved position.** If the program is started again, it prints all events again. Spruit doesn't save a position in a single file, so [make your code safe to repeat](production.md#restarts-and-repeated-events).
- **Care with files and paths from others.** The program opens any path that it is given, and follows links. A small file can be made so that it needs very much memory. [Check the path](production.md#security), and [limit the memory of the process](production.md#stopping-load-and-several-copies).
- **Numbers to watch.** The program says that it failed, but not how many events it read, or that it still waits for the disk. Spruit gives no logs or metrics yet, so [count and log it yourself](production.md#operations).

## Without Spruit

Spruit gives the program events, with names and types. It also checks them: the numbers have to rise, and each event needs a usable time. If one doesn't fit, Spruit reports a fault.

A Capture file is an Avro file, so a general Avro library can read `readings.avro` too. The program then gets records, and takes the fields of an event out of them itself. This is the same task with Apache's library:

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples.ApacheAvro/ReadFile.cs#print-events)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp.ApacheAvro/ReadFile.fs#print-events)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/samples/apache-avro/src/read_file.rs#print-events)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples.ApacheAvro/ReadFile.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp.ApacheAvro/ReadFile.fs), [Rust](../../../../rust/samples/apache-avro/src/read_file.rs).

Run it like the sample above, with the project `Spruit.Samples.ApacheAvro` or `Spruit.Samples.FSharp.ApacheAvro` in .NET. In Rust, use `cargo run --manifest-path rust/samples/apache-avro/Cargo.toml --bin read_file --` and the path of the file. It prints the same events. In Rust, the time is the number that the file holds, since the program doesn't turn it into a date:

# [C#](#tab/csharp)

[!code-text[](../../../../testdata/samples/expected/read-file.dotnet.txt)]

# [F#](#tab/fsharp)

[!code-text[](../../../../testdata/samples/expected/read-file.dotnet.txt)]

# [Rust](#tab/rust)

[!code-text[](../../../../testdata/samples/expected/read-file.apache-avro.rust.txt)]

---
