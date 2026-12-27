# Tell errors apart

> *A read can fail because the file is damaged, because Spruit doesn't read such a file, or because of the disk. What helps is different each time. This program tells five cases apart and prints what to do.*

<!-- markdownlint-disable MD024 -->

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples/TellErrorsApart.cs#tell-errors-apart)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp/TellErrorsApart.fs#tell-errors-apart)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/examples/tell_errors_apart.rs#tell-errors-apart)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples/TellErrorsApart.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp/TellErrorsApart.fs), [Rust](../../../../rust/crates/spruit-eventhubs/examples/tell_errors_apart.rs).

- **Damaged:** the bytes break a rule of the format. Reading them again gives the same fault, but another copy can be sound.
- **Over a limit:** limits bound the memory that one file can make Spruit use, and a sound file can go over one. The error names the limit and its value. A program can't change them yet.
- **Not a kind of file that Spruit reads:** its first bytes, its schema or its codec are not those that Spruit knows from Capture. It can be another file than you meant, or a damaged one.
- **An event that Spruit can't use:** the block could be decoded, but an event's number isn't greater than the one before it, or its time or offset can't be used.
- **The disk or the path:** the file isn't there, the program may not read it, or the disk has a fault. Another try with the same file can succeed when the cause is gone. It begins again at the first event.

Three things to know before you copy it:

- **After each fault that it names, it ends with exit code 1,** so whatever started it learns of the failure.
- **The program calls every kind that it doesn't name "damaged".** That is right today, but a later version of Spruit can add kinds. In your own program, name the kinds that you act on.
- **It has no advice for a lack of memory.** In .NET, the program then ends with an `OutOfMemoryException`. In Rust, it prints the error.

The file must not change while it is read: a change can look like damage. A fault can come after good events. [Keep the good events of a damaged file](keep-good-events.md) shows how to keep them.

## Run it

From the root of the repository, with a file that is cut off:

# [C#](#tab/csharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples --framework net10.0 -- tell-errors-apart testdata/samples/readings-cut.avro
```

# [F#](#tab/fsharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples.FSharp --framework net10.0 -- tell-errors-apart testdata/samples/readings-cut.avro
```

# [Rust](#tab/rust)

```sh
cargo run --manifest-path rust/Cargo.toml -p spruit-eventhubs --example tell_errors_apart -- testdata/samples/readings-cut.avro
```

---

It prints:

[!code-text[](../../../../testdata/samples/expected/tell-errors-apart.damaged.txt)]

With `readings-many-notes.avro`, which is sound but has more entries in its header than Spruit takes, it prints:

[!code-text[](../../../../testdata/samples/expected/tell-errors-apart.limit.txt)]

With `no-such-file.avro`, which isn't there, it prints:

# [C#](#tab/csharp)

[!code-text[](../../../../testdata/samples/expected/tell-errors-apart.no-file.dotnet.txt)]

# [F#](#tab/fsharp)

[!code-text[](../../../../testdata/samples/expected/tell-errors-apart.no-file.dotnet.txt)]

# [Rust](#tab/rust)

[!code-text[](../../../../testdata/samples/expected/tell-errors-apart.no-file.rust.txt)]

---

## Before you use this in production

[From a sample to production](production.md) says what else a program needs.

- **An action for each case.** The program prints advice for a person. Yours has to act on it: get another copy of a damaged file, and try again after an error of the disk or the path if its cause may be gone. After any other error, set the file aside. [Report whatever you can't mend](production.md#faults-and-files), or the missing events go unnoticed.
- **A file that isn't there.** It can be late, or the folder in the settings can be wrong. The program can't tell the two apart. Check the folder when your program starts. Give a late file a deadline, and [raise an alarm](production.md#operations) when it has passed.
- **A new try.** It begins at the first event. If your loop acts on events, it gets those before the fault again, and has to be [safe to repeat](production.md#restarts-and-repeated-events). Wait before each try, and stop after a few.
