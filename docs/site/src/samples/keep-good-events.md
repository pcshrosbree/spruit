# Keep the good events of a damaged file

> *A file can be damaged, for example cut off by a download that stopped too early. This program keeps the events before the first fault. Then it reports what the fault is, and which good event came last.*

<!-- markdownlint-disable MD024 -->

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples/KeepGoodEvents.cs#keep-good-events)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp/KeepGoodEvents.fs#keep-good-events)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/examples/keep_good_events.rs#keep-good-events)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples/KeepGoodEvents.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp/KeepGoodEvents.fs), [Rust](../../../../rust/crates/spruit-eventhubs/examples/keep_good_events.rs).

- **The events before the fault are good.** Of a damaged block, no event comes out, and nothing after the fault does.
- **The error is for your program, not only for a person.** It has the kind of the fault as a value. If they are known, it also has the place in the file and the number of the last event that came out.
- **Not every such error means damage.** A sound file can go over one of Spruit's limits, or use a schema that Spruit doesn't read. The kind tells them apart.
- **After a fault in the file, the program ends with exit code 1.** Whatever started it then learns that the read has failed.
- **Reading the same bytes again gives the same fault.** Another copy of the file can be sound. A fault of the disk is another error, which this program doesn't catch.
- **In Rust, a fault in the file's header comes from `open`.** This program then ends with that error, and there are no good events.
- **A file cut off exactly between two blocks looks whole.** No reader can see from the file alone that something is missing at its end.

## Run it

From the root of the repository:

# [C#](#tab/csharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples --framework net10.0 -- keep-good-events testdata/samples/readings-cut.avro
```

# [F#](#tab/fsharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples.FSharp --framework net10.0 -- keep-good-events testdata/samples/readings-cut.avro
```

# [Rust](#tab/rust)

```sh
cargo run --manifest-path rust/Cargo.toml -p spruit-eventhubs --example keep_good_events -- testdata/samples/readings-cut.avro
```

---

It prints:

[!code-text[](../../../../testdata/samples/expected/keep-good-events.txt)]

## Before you use this in production

[From a sample to production](production.md) says what else a program needs.

- **A result from a part of the file.** The count covers the readable part only, and a maximum or a sum over it can be too low. Mark such a result as partial, or hold it back until you have [a sound copy](production.md#faults-and-files).
- **A file cut off between two blocks.** The program finds no fault in it, and says nothing of the missing events. [Compare its length](production.md#faults-and-files) with that of the original before you read it.
- **The good events a second time.** A sound copy gives them again. If you have used them already, a sum counts them twice. [Make your code safe to repeat](production.md#restarts-and-repeated-events).
- **All events in memory.** The program keeps them until the end, so a large file needs much memory. If the disk fails before that, they are lost, and no count is printed. [Handle each event in the loop](production.md#stopping-load-and-several-copies) if you can.

**What a run doesn't prove:** exit code 0 says that Spruit has found no fault. It doesn't say that the file is complete.

## Without Spruit

Spruit's error names the kind of the fault, `LengthExceedsInput`: a length in the file is greater than the bytes that are left. It says which event came last. It also has the place in the file, here byte 1120, which this program doesn't print. It also covers faults of the events themselves, such as a number that doesn't rise.

With Apache's library, the program also gets the records before this fault. It finds the last number in what it has kept:

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples.ApacheAvro/KeepGoodEvents.cs#keep-good-events)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp.ApacheAvro/KeepGoodEvents.fs#keep-good-events)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/samples/apache-avro/src/keep_good_events.rs#keep-good-events)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples.ApacheAvro/KeepGoodEvents.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp.ApacheAvro/KeepGoodEvents.fs), [Rust](../../../../rust/samples/apache-avro/src/keep_good_events.rs).

Run it like the sample above, with the project `Spruit.Samples.ApacheAvro` or `Spruit.Samples.FSharp.ApacheAvro` in .NET. In Rust, use `cargo run --manifest-path rust/samples/apache-avro/Cargo.toml --bin keep_good_events --` and the path of the file. It prints:

# [C#](#tab/csharp)

[!code-text[](../../../../testdata/samples/expected/keep-good-events.apache-avro.dotnet.txt)]

# [F#](#tab/fsharp)

[!code-text[](../../../../testdata/samples/expected/keep-good-events.apache-avro.dotnet.txt)]

# [Rust](#tab/rust)

[!code-text[](../../../../testdata/samples/expected/keep-good-events.apache-avro.rust.txt)]

---
