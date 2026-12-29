# Read properties and fields

> *A sender can give an event properties of its own, such as `battery`, and can fill in fields of the message, such as its id. This program prints both, each property with its type.*

<!-- markdownlint-disable MD024 -->

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples/ReadProperties.cs#properties)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadProperties.fs#properties)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/examples/read_properties.rs#properties)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples/ReadProperties.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadProperties.fs), [Rust](../../../../rust/crates/spruit-eventhubs/examples/read_properties.rs).

- **A property has one of five types:** a 64-bit integer, a 64-bit floating-point number, text, bytes, or null. A key with a null value is there, and a key that is missing is not.
- **Fields have names and types of their own.** Times come as times, for example, and not as numbers.

## Run it

From the root of the repository:

# [C#](#tab/csharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples --framework net10.0 -- read-properties testdata/samples/readings.avro
```

# [F#](#tab/fsharp)

```sh
dotnet run --project dotnet/samples/Spruit.Samples.FSharp --framework net10.0 -- read-properties testdata/samples/readings.avro
```

# [Rust](#tab/rust)

```sh
cargo run --manifest-path rust/Cargo.toml -p spruit-eventhubs --example read_properties -- testdata/samples/readings.avro
```

---

It prints:

# [C#](#tab/csharp)

[!code-text[](../../../../testdata/samples/expected/read-properties.dotnet.txt)]

# [F#](#tab/fsharp)

[!code-text[](../../../../testdata/samples/expected/read-properties.dotnet.txt)]

# [Rust](#tab/rust)

[!code-text[](../../../../testdata/samples/expected/read-properties.rust.txt)]

---

The order of the properties differs between .NET and Rust. Don't rely on it.

## Before you use this in production

[From a sample to production](production.md) says what else a program needs.

- **A missing value taken for a value.** For an empty battery, the program prints 0 %. If `battery` is missing, null or not a floating-point number, it leaves that line out, without a warning. In yours, a missing value must not become zero. If you need it, treat the event as [one that you can't process](act-safely.md#rejected-events).
- **A value that was lost.** Spruit leaves a property out if, for example, Capture couldn't store its value. The program then prints nothing for it, as if the event had never had it. In .NET, `FindProperty` on the event tells the two apart. In Rust, look in the list of dropped keys, `dropped()`, for a property of that name.
- **A value that can't be right.** The program would also print that a battery is 400 % full, or less than empty. [Check the range](production.md#security).
- **Trust in what the sender wrote.** The sender chooses all properties and fields, so none of them proves who sent the event. They can hold private data, or line breaks that look like another line of output, and the program prints them. [Keep private data out of logs](production.md#security), and escape line breaks in what you print.

## Without Spruit

Spruit keeps the message's fields apart from what the hub wrote. In the file, a message's id stands in one map with the event's time and its partition key. Spruit gives each field a name and a type, and each property one of the five types.

With Apache's library, the program gets the two maps. It looks up the message's fields by the keys that Capture gives them, and checks the type of each property value:

# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples.ApacheAvro/ReadProperties.cs#properties)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp.ApacheAvro/ReadProperties.fs#properties)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/samples/apache-avro/src/read_properties.rs#properties)]

---

The whole files: [C#](../../../../dotnet/samples/Spruit.Samples.ApacheAvro/ReadProperties.cs), [F#](../../../../dotnet/samples/Spruit.Samples.FSharp.ApacheAvro/ReadProperties.fs), [Rust](../../../../rust/samples/apache-avro/src/read_properties.rs).

Run it like the sample above, with the project `Spruit.Samples.ApacheAvro` or `Spruit.Samples.FSharp.ApacheAvro` in .NET. In Rust, use `cargo run --manifest-path rust/samples/apache-avro/Cargo.toml --bin read_properties --` and the path of the file. It prints the same as the sample above. The Rust program sorts the properties, since the library's map has no fixed order.
