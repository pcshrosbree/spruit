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
- **The handler refuses a temperature that isn't finite.** In C# and F#, the JSON library reads `1e400` as infinity, and that would stay the highest temperature for good.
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

Two tests run, and they pass. The second one is in the whole file only: it gives the handler a temperature that isn't finite. To see the first one fail, take the check for heartbeats out of the handler.

## Before you use this in production

[From a sample to production](production.md) says what else a program needs, and what else to test.

- **A wrong value that stays the highest.** The handler takes every finite number. One reading in Fahrenheit, or a sensor that reports 1000 degrees, stays the highest until a higher one comes. [Refuse an unexpected unit or a value out of range](production.md#security), and test that a refused reading leaves the maximum as it was.
- **Memory that the sender controls.** The handler keeps one entry for each name of a sensor, and the sender chooses the names. New names without end need memory without end. Check them against a list that you know, or [limit what you keep](production.md#stopping-load-and-several-copies).
- **A body that isn't what you expect.** An event without a body counts as a heartbeat here: check that this is so in your hub. At any other body that isn't such JSON, the handler fails, and the loop with it. Decide what your program does then, and test it. If later events don't depend on it, [save it, report it and go on](production.md#faults-and-files). Otherwise stop.
- **A result from a part of the file.** After a fault or a stop in the middle, the handler has the highest of the events so far. Test that your program marks this result as partial or holds it back, and that it doesn't [note the file as finished](production.md#restarts-and-repeated-events).

**What this test doesn't prove:** the one shown here covers six good events, read once and to the end. It says nothing about a damaged file, a stop in the middle or a restart, and [the result is only in memory](production.md#restarts-and-repeated-events).
