# Read bodies as JSON

> *An event's body is bytes. This program reads it as JSON with the usual library of each language. It also tells an event with an empty body from one that has none.*

<!-- markdownlint-disable MD024 -->

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples/ReadJsonBodies.cs#json-bodies)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadJsonBodies.fs#json-bodies)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/examples/read_json_bodies.rs#json-bodies)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples/ReadJsonBodies.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadJsonBodies.fs), [Rust](../../../../rust/crates/spruit-eventhubs/examples/read_json_bodies.rs).

- **Spruit doesn't look into the body.** It gives the bytes as they are stored. Here, a body that isn't empty should look like `{"sensor": "north", "celsius": 21.5}`. If it isn't JSON, or one of the two is missing, the program ends with an error.
- **An empty body and no body are different events.** An event without a body is rare. In .NET, `Body` is empty for both, and `HasBody` tells them apart. In Rust, `body()` is `None` if there is none.

## Run it

From the root of the repository:

# [C#](#tab/csharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples --framework net10.0 -- read-json-bodies testdata/samples/readings.avro
```

# [F#](#tab/fsharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples.FSharp --framework net10.0 -- read-json-bodies testdata/samples/readings.avro
```

# [Rust](#tab/rust)

```sh
cargo run --manifest-path rust/Cargo.toml -p spruit-eventhubs --example read_json_bodies -- testdata/samples/readings.avro
```

---

It prints:

[!code-text[](../../../../testdata/samples/expected/read-json-bodies.txt)]
