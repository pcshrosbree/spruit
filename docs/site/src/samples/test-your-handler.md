# Test your own handler

> *A handler is the part of your program that takes one event. This test gives it the events of a small Capture file and checks the result. It needs no Azure and no network, so it can run in CI.*

<!-- markdownlint-disable MD024 -->

The handler keeps the highest temperature of each sensor. The test stands below it:

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples.Handler.Tests/HighestReadingsTests.cs#test-your-handler)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp.Handler.Tests/HighestReadingsTests.fs#test-your-handler)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/tests/test_your_handler.rs#test-your-handler)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples.Handler.Tests/HighestReadingsTests.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp.Handler.Tests/HighestReadingsTests.fs), [Rust](../../../../rust/crates/spruit-eventhubs/tests/test_your_handler.rs).

- **The handler gets real events.** Spruit decodes the file as it does in your program, so the test also covers how your code reads a body.
- **The handler doesn't know where an event comes from.** It takes one event, and opens no file itself. That is what makes the test so short.
- **The file has the special cases.** Two of its six events are heartbeats: one has an empty body, and one has none. Without the check for them, the test fails.
- **The file belongs to the test.** Keep it in your repository. In .NET, the project file copies it to the folder in which the test runs ([C#](../../../../dotnet/samples/Spruit.Samples.Handler.Tests/Spruit.Samples.Handler.Tests.csproj), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp.Handler.Tests/Spruit.Samples.FSharp.Handler.Tests.fsproj)). In Rust, the path begins at the folder of your crate.
- **Use invented events.** A file from your own hub holds real data, which doesn't belong in a repository.
- **The test libraries are your choice.** In .NET, the tests here use xUnit, with Shouldly in C# and Unquote in F#. In Rust, they need none. Spruit doesn't ask for any.

This tests the handler with one file. A gap, an outage or the switch to live events needs a simulated service, which is planned: see [Testing a program that uses Spruit](../../../design/testing-programs.md).

## Run it

From the root of the repository:

# [C#](#tab/csharp)

```sh
dotnet test --project dotnet/samples/Spruit.Samples.Handler.Tests --framework net10.0
```

# [F#](#tab/fsharp)

```sh
dotnet test --project dotnet/samples/Spruit.Samples.FSharp.Handler.Tests --framework net10.0
```

# [Rust](#tab/rust)

```sh
cargo test --manifest-path rust/Cargo.toml -p spruit-eventhubs --test test_your_handler
```

---

One test runs, and it passes. To see it fail, take the check for heartbeats out of the handler.

## Before you use this in production

The handler and its test leave these out. [From a sample to production](production.md) has more on each, and what else to think of.

- **A test with an event that the handler can't process.** A body that isn't empty and isn't JSON makes the handler fail, and the loop with it. Decide what your program does then, and test it. [First save the event and report it, then go on](production.md#faults-and-files). If saving fails, stop.
- **Tests with a damaged file and with a stop in the middle.** Check that your program [reports the file as incomplete](production.md#faults-and-files). After a stop, it has to [finish the current event](production.md#stopping-load-and-several-copies), and must not take the file for finished.
- **A test with repeated events.** After a restart, events come again. This handler keeps a maximum, so that does no harm. One that counts or adds up would be wrong. Give the file twice to the same handler, without a new start in between, and [check that the result stays the same](production.md#restarts-and-repeated-events).
- **A place for the result.** The handler keeps it in memory, so it is gone when the program ends. [Save it when the file is finished](production.md#restarts-and-repeated-events).
